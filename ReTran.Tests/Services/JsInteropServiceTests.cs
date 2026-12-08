using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using ReTran_App.Services;

public class JsInteropServiceTests
{
    [Fact]
    public async Task Initialize_ImportsTrackedModuleFromUiStaticAssets()
    {
        var module = new RecordingJSObjectReference();
        var runtime = new RecordingJSRuntime(module);
        await using var service = new JsInteropService();
        service.Initialize(runtime);
        service.NotifyWebViewReady();

        await service.SetThemeAsync("dark");

        (string Identifier, object?[]? Arguments) import = Assert.Single(runtime.Calls);
        Assert.Equal("import", import.Identifier);
        Assert.Equal("./_content/ReTran.UI/build/assets/main.js", Assert.Single(import.Arguments!));
        Assert.Equal("ReTran.UI", typeof(JsInteropService).Assembly.GetName().Name);
    }

    [Fact]
    public async Task FocusInterop_ForwardsOwnedModalTrapAndReleaseToTheUiModule()
    {
        var module = new RecordingJSObjectReference();
        await using var service = new JsInteropService();
        service.Initialize(new RecordingJSRuntime(module));
        service.NotifyWebViewReady();
        MethodInfo? trap = typeof(JsInteropService).GetMethod("TrapFocusAsync");
        MethodInfo? release = typeof(JsInteropService).GetMethod("ReleaseFocusAsync");
        Assert.NotNull(trap);
        Assert.NotNull(release);

        await InvokeServiceAsync(trap!, service, new ElementReference("settings-modal"), "settings-owner");
        await InvokeServiceAsync(release!, service, "settings-owner");

        Assert.Equal(["trapFocus", "releaseFocus"], module.Calls.Select(call => call.Identifier));
        object?[] trapArguments = module.Calls[0].Arguments!;
        Assert.Equal("settings-owner", trapArguments[1]);
        Assert.Equal("settings-modal", Assert.IsType<ElementReference>(trapArguments[0]).Id);
        Assert.Equal("settings-owner", Assert.Single(module.Calls[1].Arguments!));
    }

    [Fact]
    public async Task AppearanceInterop_ForwardsOnlyCssStateAndNeverThemeOwnership()
    {
        var module = new RecordingJSObjectReference();
        await using var service = new JsInteropService();
        service.Initialize(new RecordingJSRuntime(module));
        service.NotifyWebViewReady();
        MethodInfo? apply = typeof(JsInteropService).GetMethod("ApplyAppearanceAsync");
        Assert.NotNull(apply);
        AppSettings settings = AppSettings.Default with
        {
            AppearanceGlass = "frosted",
            AppearanceGlassStrength = 73,
            WallpaperFit = "stretch",
            WallpaperOpacity = 34,
            WallpaperBlur = 16,
            WallpaperFade = false,
        };

        await InvokeServiceAsync(apply!, service, settings);

        var call = Assert.Single(module.Calls);
        Assert.Equal("applyAppearance", call.Identifier);
        JsonElement state = JsonSerializer.SerializeToElement(Assert.Single(call.Arguments!));
        Assert.Equal("frosted", state.GetProperty("glass").GetString());
        Assert.Equal(73, state.GetProperty("strength").GetInt32());
        Assert.Equal("stretch", state.GetProperty("fit").GetString());
        Assert.Equal(34, state.GetProperty("opacity").GetInt32());
        Assert.False(state.GetProperty("fade").GetBoolean());
        Assert.False(state.TryGetProperty("blur", out _));
        Assert.False(state.TryGetProperty("theme", out _));
        Assert.False(state.TryGetProperty("wallpaperAssetId", out _));
    }

    [Fact]
    public async Task WallpaperInterop_StreamsClosesAndRevokesBeforeModuleDisposal()
    {
        var module = new RecordingJSObjectReference();
        var service = new JsInteropService();
        service.Initialize(new RecordingJSRuntime(module));
        service.NotifyWebViewReady();
        MethodInfo? set = typeof(JsInteropService).GetMethod("SetWallpaperAsync");
        MethodInfo? clear = typeof(JsInteropService).GetMethod("ClearWallpaperAsync");
        Assert.NotNull(set);
        Assert.NotNull(clear);
        var stream = new MemoryStream([1, 2, 3]);

        await InvokeServiceAsync(set!, service, stream, 11);
        await InvokeServiceAsync(clear!, service);
        await service.DisposeAsync();

        Assert.False(stream.CanRead);
        Assert.Equal(["setWallpaper", "clearWallpaper", "disposeAppearance"],
            module.Calls.Select(call => call.Identifier));
        object?[] setArguments = module.Calls[0].Arguments!;
        Assert.IsType<DotNetStreamReference>(setArguments[0]);
        Assert.Equal(11, setArguments[1]);
        Assert.Equal(1, module.DisposeCalls);
    }

    private static async Task InvokeServiceAsync(
        MethodInfo method, JsInteropService service, params object?[] arguments)
    {
        object? result = method.Invoke(service, arguments);
        if (result is ValueTask valueTask) await valueTask;
        else if (result is Task task) await task;
        else Assert.Fail($"Unexpected focus interop return type: {method.ReturnType.Name}.");
    }

    private sealed class RecordingJSRuntime(IJSObjectReference module) : IJSRuntime
    {
        public List<(string Identifier, object?[]? Arguments)> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            Calls.Add((identifier, args));
            return ValueTask.FromResult((TValue)module);
        }
    }

    private sealed class RecordingJSObjectReference : IJSObjectReference
    {
        public List<(string Identifier, object?[]? Arguments)> Calls { get; } = [];
        public int DisposeCalls { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add((identifier, args));
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args) => InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.CompletedTask;
        }
    }
}
