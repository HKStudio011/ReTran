using Microsoft.AspNetCore.Components.Forms;
using ReTran_App.Services;

namespace ReTran_App.Components.Shared;

public partial class SettingsPanel
{
    private string? _importedAssetInFlight;
    private long _appearanceOwnerId;

    /// <summary>Gets this panel's claimed appearance owner ID. Lấy owner ID appearance đã claim của panel này.</summary>
    internal long AppearanceOwnerId => _appearanceOwnerId;

    private Task PreviewAppearanceAsync(AppSettings next) =>
        ChangeAppearanceAsync(next, debounce: true);

    private Task CommitAppearanceAsync(AppSettings next) =>
        ChangeAppearanceAsync(next, debounce: false);

    private async Task<AppearanceSaveOutcome> ChangeAppearanceAsync(
        AppSettings next,
        bool debounce,
        string? deleteAssetAfterSave = null)
    {
        if (_disposed) return AppearanceSaveOutcome.Aborted;
        CancelAppearanceDebounce();
        int version = ++_appearanceChangeVersion;
        AppSettings baseline = _appearancePersisted;
        AppSettings preview;
        try
        {
            preview = AppearanceRules.ApplyAppearance(baseline, ToAppearanceUpdate(next));
        }
        catch (Exception)
        {
            await RollbackAppearanceAsync(baseline);
            Toast.Show(L["settings.appearance.saveFailed"], ToastSeverity.Error);
            return AppearanceSaveOutcome.Aborted;
        }

        _appearanceDraft = preview;
        await ApplyAppearancePreviewAsync(preview);
        await RequestRenderAsync();
        if (_disposed) return AppearanceSaveOutcome.Aborted;
        if (debounce)
        {
            var delay = new CancellationTokenSource();
            _appearanceDebounce = delay;
            _appearancePendingSave = PersistAppearanceAfterDelayAsync(
                preview, version, baseline, delay.Token);
            return AppearanceSaveOutcome.Deferred;
        }

        return await PersistAppearanceAsync(
            preview,
            version,
            baseline,
            deleteAssetAfterSave,
            CancellationToken.None);
    }

    private async Task<AppearanceSaveOutcome> PersistAppearanceAfterDelayAsync(
        AppSettings requested,
        int version,
        AppSettings baseline,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(AppearanceDebounceMilliseconds, cancellationToken);
            return await PersistAppearanceAsync(
                requested, version, baseline, null, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return AppearanceSaveOutcome.Aborted;
        }
    }

    private async Task<AppearanceSaveOutcome> PersistAppearanceAsync(
        AppSettings requested,
        int version,
        AppSettings baseline,
        string? deleteAssetAfterSave,
        CancellationToken cancellationToken)
    {
        try
        {
            await _appearanceSaveGate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return AppearanceSaveOutcome.Aborted;
        }

        try
        {
            if (_disposed || version != _appearanceChangeVersion)
                return AppearanceSaveOutcome.Aborted;
            if (AppearanceRules.IsAppearanceEqual(baseline, requested))
            {
                _appearanceDraft = baseline;
                await RequestRenderAsync();
                return AppearanceSaveOutcome.Committed;
            }

            AppSettings saved;
            try
            {
                saved = SettingsStore.Update(current =>
                    AppearanceRules.ApplyAppearance(current, ToAppearanceUpdate(requested)));
            }
            catch (Exception)
            {
                if (version == _appearanceChangeVersion)
                    await RollbackAppearanceAsync(baseline);
                Toast.Show(L["settings.appearance.saveFailed"], ToastSeverity.Error);
                return AppearanceSaveOutcome.Aborted;
            }

            _appearancePersisted = saved;
            if (version == _appearanceChangeVersion)
                _appearanceDraft = saved;
            if (deleteAssetAfterSave is not null &&
                !string.Equals(deleteAssetAfterSave, saved.WallpaperAssetId, StringComparison.Ordinal))
            {
                try
                {
                    await WallpaperStore.DeleteAsync(deleteAssetAfterSave, CancellationToken.None);
                }
                catch (Exception deleteException)
                {
                    if (version != _appearanceChangeVersion)
                    {
                        Toast.Show(
                            L.Fmt("settings.appearance.deleteFailed", deleteException.Message),
                            ToastSeverity.Error);
                        return AppearanceSaveOutcome.Aborted;
                    }

                    try
                    {
                        AppSettings restored = SettingsStore.Update(current =>
                            AppearanceRules.ApplyAppearance(current, ToAppearanceUpdate(baseline)));
                        _appearancePersisted = restored;
                        await RollbackAppearanceAsync(restored);
                        Toast.Show(
                            L.Fmt("settings.appearance.deleteFailed", deleteException.Message),
                            ToastSeverity.Error);
                        return AppearanceSaveOutcome.Aborted;
                    }
                    catch (Exception rollbackException)
                    {
                        // The new settings are still authoritative. Keep their asset and the failed-
                        // delete source as recovery evidence instead of hiding either failure.
                        _appearancePersisted = saved;
                        _appearanceDraft = saved;
                        Toast.Show(
                            L.Fmt(
                                "settings.appearance.deleteRollbackFailed",
                                deleteException.Message,
                                rollbackException.Message),
                            ToastSeverity.Error);
                        return AppearanceSaveOutcome.RollbackFailed;
                    }
                }
            }
            await RequestRenderAsync();
            return AppearanceSaveOutcome.Committed;
        }
        finally
        {
            _appearanceSaveGate.Release();
        }
    }

    private async Task RollbackAppearanceAsync(AppSettings baseline)
    {
        _appearanceDraft = baseline;
        await ApplyAppearancePreviewAsync(baseline, forceWallpaperReload: true);
        await RequestRenderAsync();
    }

    /// <summary>
    /// Completes the pending appearance write before the modal removes this state owner.
    /// Hoàn tất write appearance đang chờ trước khi modal gỡ state owner này.
    /// </summary>
    internal async Task FlushAppearanceBeforeCloseAsync()
    {
        if (_disposed || _importedAssetInFlight is not null) return;
        await FlushPendingAppearanceAsync();
    }

    private async Task FlushPendingAppearanceAsync()
    {
        CancelAppearanceDebounce();
        await _appearancePendingSave;
        if (_disposed || AppearanceRules.IsAppearanceEqual(_appearanceDraft, _appearancePersisted)) return;
        int version = ++_appearanceChangeVersion;
        await PersistAppearanceAsync(
            _appearanceDraft,
            version,
            _appearancePersisted,
            null,
            CancellationToken.None);
    }

    private Task OnWallpaperSelectedAsync(InputFileChangeEventArgs args) =>
        args.FileCount == 1 ? ImportWallpaperAsync(args.File) : Task.CompletedTask;

    private async Task ImportWallpaperAsync(IBrowserFile file)
    {
        if (_appearanceBusy || _disposed) return;
        _appearanceBusy = true;
        await RequestRenderAsync();
        WallpaperAssetInfo? imported = null;
        AppearanceSaveOutcome outcome = AppearanceSaveOutcome.Aborted;
        try
        {
            await FlushPendingAppearanceAsync();
            string? oldAssetId = _appearancePersisted.WallpaperAssetId;
            await using Stream input = file.OpenReadStream(MaxWallpaperInputBytes, CancellationToken.None);
            imported = await WallpaperStore.ImportAsync(input, file.Name, CancellationToken.None);
            _importedAssetInFlight = imported.Id;
            outcome = await ChangeAppearanceAsync(
                _appearancePersisted with { WallpaperAssetId = imported.Id },
                debounce: false,
                deleteAssetAfterSave: oldAssetId);
        }
        catch (Exception)
        {
            Toast.Show(L["settings.appearance.importFailed"], ToastSeverity.Error);
        }
        finally
        {
            if (imported is not null)
            {
                bool retainedBySettings = outcome is AppearanceSaveOutcome.Committed
                    or AppearanceSaveOutcome.RollbackFailed
                    || string.Equals(
                        _appearancePersisted.WallpaperAssetId,
                        imported.Id,
                        StringComparison.Ordinal);
                if (!retainedBySettings)
                {
                    try
                    {
                        await WallpaperStore.DeleteAsync(imported.Id, CancellationToken.None);
                    }
                    catch (Exception cleanupException)
                    {
                        Toast.Show(
                            L.Fmt("settings.appearance.deleteFailed", cleanupException.Message),
                            ToastSeverity.Error);
                    }
                }
                _importedAssetInFlight = null;
            }
            _appearanceBusy = false;
            await RequestRenderAsync();
        }
    }

    private async Task RemoveWallpaperAsync()
    {
        if (_appearanceBusy || _disposed) return;
        _appearanceBusy = true;
        await RequestRenderAsync();
        try
        {
            await FlushPendingAppearanceAsync();
            string? oldAssetId = _appearancePersisted.WallpaperAssetId;
            if (oldAssetId is null) return;
            await ChangeAppearanceAsync(
                _appearancePersisted with { WallpaperAssetId = null },
                debounce: false,
                deleteAssetAfterSave: oldAssetId);
        }
        finally
        {
            _appearanceBusy = false;
            await RequestRenderAsync();
        }
    }

    private async Task ApplyAppearancePreviewAsync(
        AppSettings appearance,
        bool forceWallpaperReload = false)
    {
        if (!Js.IsAppearanceOwner(_appearanceOwnerId)) return;
        int requestVersion = ++_wallpaperPreviewVersion;
        try
        {
            await Js.ApplyOwnedAppearanceAsync(appearance, _appearanceOwnerId);
        }
        catch (Exception)
        {
            if (requestVersion == _wallpaperPreviewVersion)
                Toast.Show(L["settings.appearance.previewFailed"], ToastSeverity.Error);
            return;
        }

        if (requestVersion != _wallpaperPreviewVersion || !Js.IsAppearanceOwner(_appearanceOwnerId)) return;
        if (!forceWallpaperReload && !AppearanceRules.NeedsWallpaperReload(_previewAppearance, appearance))
        {
            _previewAppearance = appearance;
            return;
        }

        if (appearance.WallpaperAssetId is not string assetId)
        {
            try
            {
                await Js.ClearOwnedWallpaperAsync(_appearanceOwnerId);
                if (requestVersion == _wallpaperPreviewVersion)
                    _previewAppearance = appearance;
            }
            catch (Exception)
            {
                if (requestVersion == _wallpaperPreviewVersion)
                    Toast.Show(L["settings.appearance.previewFailed"], ToastSeverity.Error);
            }
            return;
        }

        try
        {
            if (!Js.IsAppearanceOwner(_appearanceOwnerId)) return;
            await using Stream stream = await WallpaperStore.OpenReadAsync(
                assetId, appearance.WallpaperBlur, CancellationToken.None);
            if (requestVersion != _wallpaperPreviewVersion || !Js.IsAppearanceOwner(_appearanceOwnerId)) return;
            await Js.SetOwnedWallpaperAsync(stream, appearance.AppearanceRevision, _appearanceOwnerId);
            if (requestVersion == _wallpaperPreviewVersion && Js.IsAppearanceOwner(_appearanceOwnerId))
                _previewAppearance = appearance;
        }
        catch (Exception)
        {
            if (requestVersion != _wallpaperPreviewVersion || !Js.IsAppearanceOwner(_appearanceOwnerId)) return;
            try
            {
                await Js.ClearOwnedWallpaperAsync(_appearanceOwnerId);
            }
            catch (Exception)
            {
                // Keep the settings fallback and report the unavailable prepared asset below.
            }
            _previewAppearance = appearance;
            Toast.Show(L["settings.appearance.wallpaperUnavailable"], ToastSeverity.Error);
        }
    }

    private void CancelAppearanceDebounce()
    {
        _appearanceDebounce?.Cancel();
        _appearanceDebounce?.Dispose();
        _appearanceDebounce = null;
    }

    private async Task StopAppearanceLifecycleAsync()
    {
        CancelAppearanceDebounce();
        await _appearanceSaveGate.WaitAsync();
        try
        {
            if (_importedAssetInFlight is not null)
            {
                // An uncommitted import belongs to its operation, not to the next Settings owner.
                _appearanceDraft = _appearancePersisted;
            }
            else if (!AppearanceRules.IsAppearanceEqual(_appearanceDraft, _appearancePersisted))
            {
                try
                {
                    AppSettings saved = SettingsStore.Update(current =>
                        AppearanceRules.ApplyAppearance(current, ToAppearanceUpdate(_appearanceDraft)));
                    _appearancePersisted = saved;
                    _appearanceDraft = saved;
                }
                catch (Exception)
                {
                    _appearanceDraft = _appearancePersisted;
                    Toast.Show(L["settings.appearance.saveFailed"], ToastSeverity.Error);
                }
            }
            _appearanceChangeVersion++;
            _wallpaperPreviewVersion++;
        }
        finally
        {
            _appearanceSaveGate.Release();
        }

        // The last write may have completed during CloseSettingsAsync. Always finish with the
        // persisted stream so an older in-flight preview cannot remain as the global appearance.
        await ApplyAppearancePreviewAsync(_appearancePersisted, forceWallpaperReload: true);
    }

    private static AppearancePreferenceUpdate ToAppearanceUpdate(AppSettings value) => new(
        value.AppearanceGlass,
        value.AppearanceGlassStrength,
        value.WallpaperAssetId,
        value.WallpaperFit,
        value.WallpaperOpacity,
        value.WallpaperBlur,
        value.WallpaperFade);

    private enum AppearanceSaveOutcome
    {
        Deferred,
        Committed,
        Aborted,
        RollbackFailed,
    }
}
