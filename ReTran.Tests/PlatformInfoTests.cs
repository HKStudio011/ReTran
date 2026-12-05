using Microsoft.Maui.Devices;
using ReTran.UI.Platform;
using ReTran_App;
using UiRenderMode = ReTran.UI.Platform.RenderMode;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PlatformStateCollection
{
    public const string Name = "ReTran.UI mutable platform state";
}

[Collection(PlatformStateCollection.Name)]
public class PlatformInfoTests
{
    [Theory]
    [InlineData(HostPlatform.Android, PlatformGroup.Maui)]
    [InlineData(HostPlatform.Ios, PlatformGroup.Maui)]
    [InlineData(HostPlatform.MacCatalyst, PlatformGroup.Maui)]
    [InlineData(HostPlatform.Windows, PlatformGroup.Maui)]
    [InlineData(HostPlatform.Linux, PlatformGroup.Maui)]
    [InlineData(HostPlatform.Server, PlatformGroup.Blazor)]
    [InlineData(HostPlatform.WebAssembly, PlatformGroup.Blazor)]
    public void SetPlatform_MapsEveryHostToItsPlatformGroup(
        HostPlatform hostPlatform,
        PlatformGroup expectedGroup)
    {
        PlatformInfo.SetPlatform(hostPlatform);

        Assert.Equal(hostPlatform, PlatformInfo.Platform);
        Assert.Equal(expectedGroup, PlatformInfo.Group);
    }

    [Theory]
    [InlineData(UiRenderMode.Server)]
    [InlineData(UiRenderMode.WebAssembly)]
    [InlineData(UiRenderMode.Auto)]
    public void ResolveRenderMode_OnMaui_ReturnsNull(UiRenderMode renderMode)
    {
        PlatformInfo.SetPlatform(HostPlatform.Windows);

        Assert.Null(PlatformInfo.ResolveRenderMode(renderMode));
    }

    [Fact]
    public void MapDevicePlatform_WinUI_ReturnsWindowsHost()
    {
        HostPlatform hostPlatform = MauiProgram.MapDevicePlatform(DevicePlatform.WinUI);

        Assert.Equal(HostPlatform.Windows, hostPlatform);
    }

    [Fact]
    public void MapDevicePlatform_UnknownPlatform_ThrowsNotSupportedException()
    {
        DevicePlatform unknownPlatform = DevicePlatform.Create("unknown-test-platform");

        Assert.Throws<NotSupportedException>(() => MauiProgram.MapDevicePlatform(unknownPlatform));
    }
}
