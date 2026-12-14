using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.Appearance;
using Xunit;
using Color = System.Drawing.Color;
using ImageFormat = System.Drawing.Imaging.ImageFormat;

public class OverlayStateTests
{
    [Fact]
    public void Publish_Twice_WithoutRead_DropsFirst()
    {
        var state = new OverlayState();
        int events = 0;
        state.Changed += () => events++;
        state.Publish(new OverlayFrame(1920, 1080, DateTime.UtcNow,
            new[] { new OverlayBox(0.1, 0.1, 0.2, 0.05, "a", "A") }));
        state.Publish(new OverlayFrame(1920, 1080, DateTime.UtcNow,
            new[] { new OverlayBox(0.2, 0.2, 0.2, 0.05, "b", "B") }));
        Assert.Equal("b", state.Latest!.Boxes[0].Text);
        Assert.Equal(2, events);
    }

    [Fact]
    public void OverlayFrame_OldPositionalCall_DefaultsCornerTicksTrue()
    {
        var frame = new OverlayFrame(640, 360, DateTime.UnixEpoch, []);

        Assert.True(frame.CornerTicks);
    }

    [Fact]
    public void Publish_FrameWithCornerTicksFalse_PreservesFlag()
    {
        var state = new OverlayState();
        var frame = new OverlayFrame(640, 360, DateTime.UnixEpoch, [], CornerTicks: false);

        state.Publish(frame);

        Assert.False(state.Latest!.CornerTicks);
    }

    [Fact]
    public void Clear_ResetsLatest_AndRaisesOnce()
    {
        var state = new OverlayState();
        state.Publish(new OverlayFrame(1920, 1080, DateTime.UtcNow,
            new[] { new OverlayBox(0.1, 0.1, 0.2, 0.05, "a", "A") }));

        // Chỉ đếm event do Clear gây ra — publish ở trên đã nổ Changed của riêng nó.
        int events = 0;
        state.Changed += () => events++;

        state.Clear();

        // Latest == null là hợp lệ "snapshot rỗng" mà Task 9 dựa vào cho OBS Browser Source.
        Assert.Null(state.Latest);
        Assert.Equal(1, events);

        // Đường dừng có thể nổ hai event (PipelineStateChanged + StateChanged) ⇒ Clear lần hai
        // phải im lặng, nếu không feed sẽ gửi payload rỗng trùng lặp.
        state.Clear();
        Assert.Null(state.Latest);
        Assert.Equal(1, events);
    }

    [Fact]
    public void Clear_OnEmptyState_RaisesNothing()
    {
        var state = new OverlayState();
        int events = 0;
        state.Changed += () => events++;

        state.Clear();

        Assert.Null(state.Latest);
        Assert.Equal(0, events);
    }

    [Fact]
    public void Clear_ThenPublish_PublishesAgain()
    {
        var state = new OverlayState();
        state.Publish(new OverlayFrame(1920, 1080, DateTime.UtcNow,
            new[] { new OverlayBox(0.1, 0.1, 0.2, 0.05, "a", "A") }));
        state.Clear();

        state.Publish(new OverlayFrame(1920, 1080, DateTime.UtcNow,
            new[] { new OverlayBox(0.2, 0.2, 0.2, 0.05, "b", "B") }));

        // Clear chỉ xóa khung, không khóa session: phiên mới phải publish lại bình thường.
        Assert.Equal("b", state.Latest!.Boxes[0].Text);
    }

    [Fact]
    public void OverlayFrame_AppearanceIsOptionalLastAndSerializationContainsNoSessionSecrets()
    {
        var oldFrame = new OverlayFrame(640, 360, DateTime.UnixEpoch, [], CornerTicks: false);
        var appearance = new OverlayAppearanceSnapshot(
            "frosted", 70, "fit", 30, 4, false, 9, HasWallpaper: true);
        var frame = new OverlayFrame(
            640, 360, DateTime.UnixEpoch, [], CornerTicks: false, appearance);

        Assert.Null(oldFrame.Appearance);
        Assert.Same(appearance, frame.Appearance);
        string json = JsonSerializer.Serialize(frame);
        Assert.DoesNotContain("wallpaperPath", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("assetId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Path", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Clear_ReleasesTheLatestSceneWallpaperReference()
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-overlay-scene-{Guid.NewGuid():N}");
        var store = new AppWallpaperStore(root);
        try
        {
            WallpaperAssetInfo asset = await ImportPngAsync(store);
            SessionWallpaperCopy first = await store.PrepareSessionCopyAsync(
                asset.Id, 0, 1, CancellationToken.None);
            first.CompleteStart();
            string scenePath = first.Path;
            var state = new OverlayState(store);
            state.Publish(new OverlayFrame(640, 360, DateTime.UnixEpoch, [],
                Appearance: new OverlayAppearanceSnapshot(
                    "off", 60, "fill", 25, 0, true, 1, HasWallpaper: true)));
            first.Dispose(); // The session ended; only OverlayState's scene reference remains.

            SessionWallpaperCopy second = await store.PrepareSessionCopyAsync(
                asset.Id, 0, 2, CancellationToken.None);
            second.CompleteStart();
            second.Dispose();
            SessionWallpaperCopy third = await store.PrepareSessionCopyAsync(
                asset.Id, 0, 3, CancellationToken.None);
            third.CompleteStart();

            Assert.True(File.Exists(scenePath));
            state.Clear();
            Assert.False(File.Exists(scenePath));
            third.Dispose();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<WallpaperAssetInfo> ImportPngAsync(AppWallpaperStore store)
    {
        using var bitmap = new Bitmap(2, 2);
        using (Graphics graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.SlateBlue);
        using var input = new MemoryStream();
        bitmap.Save(input, ImageFormat.Png);
        input.Position = 0;
        return await store.ImportAsync(input, "scene.png", CancellationToken.None);
    }
}
