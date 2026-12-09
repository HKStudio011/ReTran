using System.Drawing;
using System.Drawing.Imaging;
using ReTran_App.Services;
using ReTran_App.Services.Appearance;
using Color = System.Drawing.Color;
using ImageFormat = System.Drawing.Imaging.ImageFormat;

namespace ReTran.Tests.Appearance;

public sealed class AppWallpaperSessionStoreTests
{
    [Fact]
    public async Task SessionCopy_SourceReplacementAndRemoval_PreservesActiveBytesAndRevisionIdentity()
    {
        using var fx = new SessionStoreFixture();
        WallpaperAssetInfo original = await fx.ImportPngAsync(Color.DarkRed);
        SessionWallpaperCopy active = await fx.Store.PrepareSessionCopyAsync(
            original.Id, 0, 7, CancellationToken.None);
        active.CompleteStart();
        byte[] expected = await File.ReadAllBytesAsync(active.Path);

        WallpaperAssetInfo replacement = await fx.ImportPngAsync(Color.DarkBlue);
        await fx.Store.DeleteAsync(original.Id, CancellationToken.None);
        SessionWallpaperCopy sameRevision = await fx.Store.PrepareSessionCopyAsync(
            replacement.Id, 0, 7, CancellationToken.None);
        await fx.Store.DeleteAsync(replacement.Id, CancellationToken.None);

        Assert.Equal(active.Path, sameRevision.Path);
        Assert.Equal(expected, await File.ReadAllBytesAsync(sameRevision.Path));
        await using Stream lateRead = await fx.Store.OpenSessionReadAsync(7, CancellationToken.None);
        Assert.Equal(expected, await ReadAllBytesAsync(lateRead));

        sameRevision.Dispose();
        active.Dispose();
    }

    [Fact]
    public async Task SessionCopies_RetainOnlyCurrentAndPrevious_AndRejectEvictedReads()
    {
        using var fx = new SessionStoreFixture();
        WallpaperAssetInfo asset = await fx.ImportPngAsync(Color.ForestGreen);

        SessionWallpaperCopy first = await fx.Store.PrepareSessionCopyAsync(
            asset.Id, 0, 1, CancellationToken.None);
        first.CompleteStart();
        string evictedPath = first.Path;
        first.Dispose();

        SessionWallpaperCopy second = await fx.Store.PrepareSessionCopyAsync(
            asset.Id, 0, 2, CancellationToken.None);
        second.CompleteStart();
        second.Dispose();

        SessionWallpaperCopy third = await fx.Store.PrepareSessionCopyAsync(
            asset.Id, 0, 3, CancellationToken.None);
        third.CompleteStart();

        Assert.False(File.Exists(evictedPath));
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            fx.Store.OpenSessionReadAsync(1, CancellationToken.None));
        await using Stream previous = await fx.Store.OpenSessionReadAsync(2, CancellationToken.None);
        await using Stream current = await fx.Store.OpenSessionReadAsync(3, CancellationToken.None);
        Assert.True(previous.CanRead);
        Assert.True(current.CanRead);

        third.Dispose();
    }

    [Fact]
    public async Task SessionCopyEviction_DefersDeleteUntilSceneSessionAndObsReferencesFinish()
    {
        using var fx = new SessionStoreFixture();
        WallpaperAssetInfo asset = await fx.ImportPngAsync(Color.Goldenrod);
        SessionWallpaperCopy first = await fx.Store.PrepareSessionCopyAsync(
            asset.Id, 0, 11, CancellationToken.None);
        first.CompleteStart();
        string evictedPath = first.Path;
        IDisposable scene = Assert.IsAssignableFrom<IDisposable>(fx.Store.AcquireSessionReference(11));
        Stream obs = await fx.Store.OpenSessionReadAsync(11, CancellationToken.None);

        SessionWallpaperCopy second = await fx.Store.PrepareSessionCopyAsync(
            asset.Id, 0, 12, CancellationToken.None);
        second.CompleteStart();
        second.Dispose();
        SessionWallpaperCopy third = await fx.Store.PrepareSessionCopyAsync(
            asset.Id, 0, 13, CancellationToken.None);
        third.CompleteStart();

        Assert.True(File.Exists(evictedPath));
        Assert.Null(fx.Store.AcquireSessionReference(11));
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            fx.Store.OpenSessionReadAsync(11, CancellationToken.None));

        first.Dispose();
        scene.Dispose();
        Assert.True(File.Exists(evictedPath));
        obs.Dispose();
        Assert.False(File.Exists(evictedPath));

        third.Dispose();
    }

    [Fact]
    public async Task UnownedSessionCopy_DisposeRemovesOnlyTheNewCopy()
    {
        using var fx = new SessionStoreFixture();
        WallpaperAssetInfo asset = await fx.ImportPngAsync(Color.MediumPurple);
        SessionWallpaperCopy current = await fx.Store.PrepareSessionCopyAsync(
            asset.Id, 0, 21, CancellationToken.None);
        current.CompleteStart();
        SessionWallpaperCopy unowned = await fx.Store.PrepareSessionCopyAsync(
            asset.Id, 0, 22, CancellationToken.None);
        string unownedPath = unowned.Path;

        unowned.Dispose();

        Assert.False(File.Exists(unownedPath));
        Assert.True(File.Exists(current.Path));
        await using Stream currentRead = await fx.Store.OpenSessionReadAsync(21, CancellationToken.None);
        Assert.True(currentRead.CanRead);
        current.Dispose();
    }

    [Fact]
    public async Task ReopenedStore_CleansStaleSessionsWithoutRediscovery_AndLivePrepareKeepsActiveCopy()
    {
        using var fx = new SessionStoreFixture();
        WallpaperAssetInfo asset = await fx.ImportPngAsync(Color.Teal);
        SessionWallpaperCopy stale = await fx.Store.PrepareSessionCopyAsync(
            asset.Id, 0, 31, CancellationToken.None);
        stale.CompleteStart();
        string stalePath = stale.Path;
        byte[] expectedBytes = await File.ReadAllBytesAsync(stalePath);
        string sourcePath = Path.Combine(fx.Root, "sources", $"{asset.Id}.png");
        string preparedPath = Path.Combine(fx.Root, "prepared", $"{asset.Id}.0.png");
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePath);
        byte[] preparedBytes = await File.ReadAllBytesAsync(preparedPath);
        string crashLeftPath = Path.Combine(fx.Root, "sessions", "999.png");
        File.Copy(stalePath, crashLeftPath);
        stale.Dispose(); // Normal Stop leaves no live lease; crash-left 999.png never had an index.

        var reopened = new AppWallpaperStore(fx.Root);

        Assert.False(File.Exists(stalePath));
        Assert.False(File.Exists(crashLeftPath));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(sourcePath));
        Assert.Equal(preparedBytes, await File.ReadAllBytesAsync(preparedPath));
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            reopened.OpenSessionReadAsync(31, CancellationToken.None));

        SessionWallpaperCopy retry = await reopened.PrepareSessionCopyAsync(
            asset.Id, 0, 31, CancellationToken.None);
        retry.CompleteStart();
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(retry.Path));

        SessionWallpaperCopy next = await reopened.PrepareSessionCopyAsync(
            asset.Id, 0, 32, CancellationToken.None);
        Assert.True(File.Exists(retry.Path));
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(retry.Path));

        next.Dispose();
        retry.Dispose();
    }

    [Fact]
    public async Task ReopenedStore_DenyDeleteLock_RetainsStaleCleanupUntilRetryReplacesBytes()
    {
        using var fx = new SessionStoreFixture();
        WallpaperAssetInfo original = await fx.ImportPngAsync(Color.DarkRed);
        WallpaperAssetInfo replacement = await fx.ImportPngAsync(Color.DarkBlue);
        SessionWallpaperCopy abandoned = await fx.Store.PrepareSessionCopyAsync(
            original.Id, 0, 41, CancellationToken.None);
        byte[] staleBytes = await File.ReadAllBytesAsync(abandoned.Path);
        PreparedWallpaperAsset preparedReplacement = await fx.Store.PrepareAsync(replacement.Id, 0, CancellationToken.None);
        byte[] expectedBytes = await File.ReadAllBytesAsync(preparedReplacement.Path);
        Assert.NotEqual(staleBytes, expectedBytes);
        using var denyDelete = new FileStream(
            abandoned.Path, FileMode.Open, FileAccess.Read, FileShare.Read);

        var reopened = new AppWallpaperStore(fx.Root);
        await Assert.ThrowsAsync<IOException>(() => reopened.PrepareSessionCopyAsync(
            replacement.Id, 0, 41, CancellationToken.None));

        denyDelete.Dispose();
        SessionWallpaperCopy retry = await reopened.PrepareSessionCopyAsync(
            replacement.Id, 0, 41, CancellationToken.None);

        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(retry.Path));
        retry.CompleteStart();
        await using Stream opened = await reopened.OpenSessionReadAsync(41, CancellationToken.None);
        Assert.Equal(expectedBytes, await ReadAllBytesAsync(opened));
        retry.Dispose();
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var output = new MemoryStream();
        await stream.CopyToAsync(output);
        return output.ToArray();
    }

    private sealed class SessionStoreFixture : IDisposable
    {
        public SessionStoreFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), $"retran-session-wallpaper-{Guid.NewGuid():N}");
            Store = new AppWallpaperStore(Root);
        }

        public string Root { get; }
        public AppWallpaperStore Store { get; }

        public async Task<WallpaperAssetInfo> ImportPngAsync(Color color)
        {
            using var bitmap = new Bitmap(3, 2);
            using (Graphics graphics = Graphics.FromImage(bitmap)) graphics.Clear(color);
            using var input = new MemoryStream();
            bitmap.Save(input, ImageFormat.Png);
            input.Position = 0;
            return await Store.ImportAsync(input, "wallpaper.png", CancellationToken.None);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
