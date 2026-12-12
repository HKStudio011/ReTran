using System.Runtime.CompilerServices;
using System.Text.Json;
using ReTran_App.Services.Appearance;

namespace ReTran.Tests.Perf;

public sealed class AppearanceMemoryProbeTests
{
    [Fact]
    public void Collect_AfterGarbage_ReducesRetainedManagedMemory()
    {
        AllocateGarbage();

        AppearanceMemoryGcSample sample = AppearanceMemoryProbe.Collect("unit-garbage");

        Assert.Equal("unit-garbage", sample.Id);
        Assert.True(sample.ManagedAfterBytes < sample.ManagedBeforeBytes,
            $"Expected unreachable garbage to be collected: {sample.ManagedBeforeBytes} -> {sample.ManagedAfterBytes}");
        Assert.True(sample.Gen2Collections > 0);
        Assert.True(sample.TotalAllocatedBytes > 0);
    }

    [Fact]
    public async Task RunAsync_CollectCommand_WritesActualPostGcResponse()
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-memory-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string control = Path.Combine(root, "app-memory-control.json");
        await File.WriteAllTextAsync(control, "{\"id\":\"collect-1\",\"action\":\"collect\"}");
        using var lifetime = new CancellationTokenSource();
        Task probe = AppearanceMemoryProbe.RunAsync(control, lifetime.Token);
        string response = Path.Combine(root, "app-memory-response-collect-1.json");
        try
        {
            for (int attempt = 0; attempt < 100 && !File.Exists(response); attempt++)
                await Task.Delay(50);
            Assert.True(File.Exists(response), "The probe did not write a collection response.");
            using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(response));
            Assert.Equal("collect-1", document.RootElement.GetProperty("id").GetString());
            Assert.True(document.RootElement.GetProperty("processId").GetInt32() > 0);
            Assert.True(document.RootElement.GetProperty("managedAfterBytes").GetInt64() > 0);
            Assert.True(document.RootElement.GetProperty("privateBytes64").GetInt64() > 0);
            Assert.True(document.RootElement.GetProperty("workingSet64").GetInt64() > 0);
        }
        finally
        {
            lifetime.Cancel();
            await probe;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DefaultAppAssembly_DoesNotContainMemoryProbe()
    {
        Assert.Null(typeof(AppWallpaperStore).Assembly.GetType(
            "ReTran_App.Services.Appearance.AppearanceMemoryProbe"));
        Assert.Null(typeof(AppWallpaperStore).Assembly.GetType(
            "ReTran_App.Services.Appearance.AppearanceMemoryGcSample"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateGarbage()
    {
        var garbage = new List<byte[]>(128);
        for (int index = 0; index < 128; index++) garbage.Add(new byte[16 * 1024]);
        GC.KeepAlive(garbage);
        garbage = null;
    }
}
