using Microsoft.AspNetCore.Components.Forms;
using ReTran_App.Services;

namespace ReTran_App.Components.Shared;

public partial class SettingsPanel
{
    private Task PreviewAppearanceAsync(AppSettings next) =>
        ChangeAppearanceAsync(next, debounce: true);

    private Task CommitAppearanceAsync(AppSettings next) =>
        ChangeAppearanceAsync(next, debounce: false);

    private async Task ChangeAppearanceAsync(
        AppSettings next,
        bool debounce,
        string? importedAssetId = null,
        string? deleteAssetAfterSave = null)
    {
        if (_disposed) return;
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
            return;
        }

        _appearanceDraft = preview;
        await ApplyAppearancePreviewAsync(preview);
        await RequestRenderAsync();
        if (debounce)
        {
            var delay = new CancellationTokenSource();
            _appearanceDebounce = delay;
            _appearancePendingSave = PersistAppearanceAfterDelayAsync(
                preview, version, baseline, delay.Token);
            return;
        }

        await PersistAppearanceAsync(
            preview,
            version,
            baseline,
            importedAssetId,
            deleteAssetAfterSave,
            CancellationToken.None);
    }

    private async Task PersistAppearanceAfterDelayAsync(
        AppSettings requested,
        int version,
        AppSettings baseline,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(AppearanceDebounceMilliseconds, cancellationToken);
            await PersistAppearanceAsync(
                requested, version, baseline, null, null, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer preview owns the next persistence pass.
        }
    }

    private async Task PersistAppearanceAsync(
        AppSettings requested,
        int version,
        AppSettings baseline,
        string? importedAssetId,
        string? deleteAssetAfterSave,
        CancellationToken cancellationToken)
    {
        try
        {
            await _appearanceSaveGate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            if (version != _appearanceChangeVersion) return;
            if (importedAssetId is null && AppearanceRules.IsAppearanceEqual(baseline, requested))
            {
                _appearanceDraft = baseline;
                await RequestRenderAsync();
                return;
            }

            AppSettings saved;
            try
            {
                saved = SettingsStore.Update(current =>
                    AppearanceRules.ApplyAppearance(current, ToAppearanceUpdate(requested)));
            }
            catch (Exception)
            {
                if (importedAssetId is not null)
                    await TryDeleteWallpaperAsync(importedAssetId);
                if (version == _appearanceChangeVersion)
                    await RollbackAppearanceAsync(baseline);
                Toast.Show(L["settings.appearance.saveFailed"], ToastSeverity.Error);
                return;
            }

            _appearancePersisted = saved;
            if (version == _appearanceChangeVersion)
                _appearanceDraft = saved;
            if (deleteAssetAfterSave is not null &&
                !string.Equals(deleteAssetAfterSave, saved.WallpaperAssetId, StringComparison.Ordinal))
            {
                await TryDeleteWallpaperAsync(deleteAssetAfterSave);
            }
            await RequestRenderAsync();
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
        try
        {
            await FlushPendingAppearanceAsync();
            string? oldAssetId = _appearancePersisted.WallpaperAssetId;
            await using Stream input = file.OpenReadStream(MaxWallpaperInputBytes, CancellationToken.None);
            WallpaperAssetInfo imported = await WallpaperStore.ImportAsync(
                input, file.Name, CancellationToken.None);
            await ChangeAppearanceAsync(
                _appearancePersisted with { WallpaperAssetId = imported.Id },
                debounce: false,
                importedAssetId: imported.Id,
                deleteAssetAfterSave: oldAssetId);
        }
        catch (Exception)
        {
            Toast.Show(L["settings.appearance.importFailed"], ToastSeverity.Error);
        }
        finally
        {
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
        int requestVersion = ++_wallpaperPreviewVersion;
        try
        {
            await Js.ApplyAppearanceAsync(appearance);
        }
        catch (Exception)
        {
            if (requestVersion == _wallpaperPreviewVersion)
                Toast.Show(L["settings.appearance.previewFailed"], ToastSeverity.Error);
            return;
        }

        if (!forceWallpaperReload && !AppearanceRules.NeedsWallpaperReload(_previewAppearance, appearance))
        {
            _previewAppearance = appearance;
            return;
        }

        if (appearance.WallpaperAssetId is not string assetId)
        {
            try
            {
                await Js.ClearWallpaperAsync();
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
            await using Stream stream = await WallpaperStore.OpenReadAsync(
                assetId, appearance.WallpaperBlur, CancellationToken.None);
            if (requestVersion != _wallpaperPreviewVersion) return;
            await Js.SetWallpaperAsync(stream, appearance.AppearanceRevision);
            if (requestVersion == _wallpaperPreviewVersion)
                _previewAppearance = appearance;
        }
        catch (Exception)
        {
            if (requestVersion != _wallpaperPreviewVersion) return;
            try
            {
                await Js.ClearWallpaperAsync();
            }
            catch (Exception)
            {
                // Keep the settings fallback and report the unavailable prepared asset below.
            }
            _previewAppearance = appearance;
            Toast.Show(L["settings.appearance.wallpaperUnavailable"], ToastSeverity.Error);
        }
    }

    private async Task TryDeleteWallpaperAsync(string assetId)
    {
        try
        {
            await WallpaperStore.DeleteAsync(assetId, CancellationToken.None);
        }
        catch (Exception)
        {
            Toast.Show(L["settings.appearance.deleteFailed"], ToastSeverity.Error);
        }
    }

    private void CancelAppearanceDebounce()
    {
        _appearanceDebounce?.Cancel();
        _appearanceDebounce?.Dispose();
        _appearanceDebounce = null;
    }

    private void StopAppearanceLifecycle()
    {
        CancelAppearanceDebounce();
        _appearanceChangeVersion++;
        _wallpaperPreviewVersion++;
    }

    private static AppearancePreferenceUpdate ToAppearanceUpdate(AppSettings value) => new(
        value.AppearanceGlass,
        value.AppearanceGlassStrength,
        value.WallpaperAssetId,
        value.WallpaperFit,
        value.WallpaperOpacity,
        value.WallpaperBlur,
        value.WallpaperFade);
}
