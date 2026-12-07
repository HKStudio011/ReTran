using System.Reflection;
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

    [Fact(Skip = "US1 T003")]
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

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add((identifier, args));
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args) => InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
