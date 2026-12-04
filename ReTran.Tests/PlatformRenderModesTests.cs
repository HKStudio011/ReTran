using ReTran.UI;
using ReTran.UI.Platform;
using BlazorRenderMode = Microsoft.AspNetCore.Components.Web.RenderMode;
using UiRenderMode = ReTran.UI.Platform.RenderMode;

[Collection(PlatformStateCollection.Name)]
public class PlatformRenderModesTests
{
    [Fact]
    public void Server_OnBlazor_UsesBuiltInInteractiveServerMode()
    {
        PlatformInfo.SetPlatform(HostPlatform.Server);

        Assert.Same(BlazorRenderMode.InteractiveServer, PlatformRenderModes.Server);
        Assert.Same(BlazorRenderMode.InteractiveServer,
            PlatformInfo.ResolveRenderMode(UiRenderMode.Server));
    }

    [Fact]
    public void WebAssembly_OnBlazor_UsesBuiltInInteractiveWebAssemblyMode()
    {
        PlatformInfo.SetPlatform(HostPlatform.Server);

        Assert.Same(BlazorRenderMode.InteractiveWebAssembly, PlatformRenderModes.WebAssembly);
        Assert.Same(BlazorRenderMode.InteractiveWebAssembly,
            PlatformInfo.ResolveRenderMode(UiRenderMode.WebAssembly));
    }

    [Fact]
    public void Auto_OnBlazor_UsesBuiltInInteractiveAutoMode()
    {
        PlatformInfo.SetPlatform(HostPlatform.Server);

        Assert.Same(BlazorRenderMode.InteractiveAuto, PlatformRenderModes.Auto);
        Assert.Same(BlazorRenderMode.InteractiveAuto,
            PlatformInfo.ResolveRenderMode(UiRenderMode.Auto));
    }

    [Fact]
    public void AllModes_OnMaui_AreNull()
    {
        PlatformInfo.SetPlatform(HostPlatform.Windows);

        Assert.Null(PlatformRenderModes.Server);
        Assert.Null(PlatformRenderModes.WebAssembly);
        Assert.Null(PlatformRenderModes.Auto);
    }
}
