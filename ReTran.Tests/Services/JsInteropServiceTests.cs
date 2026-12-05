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
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args) => ValueTask.FromResult(default(TValue)!);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
