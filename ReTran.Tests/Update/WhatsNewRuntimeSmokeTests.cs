using Microsoft.Extensions.DependencyInjection;
using ReTran_App.Core;
using ReTran_App.Services.Appearance;
using ReTran_App.Services.Setup;
using ReTran_App.Services.Update;
using ReTran_App.Services.WhatsNewRuntimeSmoke;

namespace ReTran.Tests.Update;

public sealed class WhatsNewRuntimeSmokeTests
{
    [Fact]
    public async Task UpdateFixture_ControlsFullVersionAndCancelsWithoutExternalWork()
    {
        using var control = new RuntimeSmokeControl();
        var updates = new RuntimeSmokeUpdateService(control);
        control.SetState(currentVersion: "0.3.0.0", updateAvailable: true);

        Assert.Equal("0.3.0.0", updates.CurrentVersion);
        ReleaseInfo? release = await updates.CheckForUpdatesAsync();
        Assert.NotNull(release);
        Assert.Equal("v99.0.0", release.TagName);
        Assert.Equal(1, control.UpdateCheckCalls);
        Assert.True(updates.IsUpdateAvailable(release));

        int progress = 0;
        using var cancellation = new CancellationTokenSource();
        Task<string?> download = updates.DownloadUpdateAsync(
            release, new Progress<int>(value => progress = value), cancellation.Token);

        Assert.Equal(1, control.DownloadCalls);
        Assert.False(download.IsCompleted);
        Assert.Null(updates.DownloadedZipPath);
        cancellation.Cancel();
        Assert.Null(await download);
        Assert.False(updates.VerifyDownloadedPackage());
        Assert.False(await updates.InstallUpdateAsync());
        Assert.Equal(0, control.ExternalRequestCalls);
    }

    [Fact]
    public void SetupFixture_ActiveCompleteAndSkipPublishRealGateStates()
    {
        using var control = new RuntimeSmokeControl();
        var setup = new RuntimeSmokeSetup(control);
        int changed = 0;
        setup.Changed += () => changed++;

        control.SetState(setup: "active");
        Assert.True(setup.IsRunning);
        Assert.False(setup.IsComplete);
        Assert.False(setup.SkippedForSession);
        Assert.True(setup.NeedsSetup());
        Assert.Equal(SetupStep.Checking, setup.Step);

        control.SetState(setup: "complete");
        Assert.False(setup.IsRunning);
        Assert.True(setup.IsComplete);
        Assert.False(setup.NeedsSetup());
        Assert.Equal(SetupStep.Done, setup.Step);

        control.SetState(setup: "failed");
        Assert.Equal(SetupStep.Failed, setup.Step);
        setup.SkipForSession();
        Assert.True(setup.SkippedForSession);
        Assert.False(setup.IsRunning);
        Assert.False(setup.NeedsSetup());
        Assert.True(changed >= 4);
    }

    [Fact]
    public async Task PipelineFixture_CaptureAndLlmTransitionsPublishToShell()
    {
        using var control = new RuntimeSmokeControl();
        var pipeline = new RuntimeSmokePipeline(control);
        int stateChanged = 0;
        int pipelineChanged = 0;
        int llmChanged = 0;
        pipeline.StateChanged += () => stateChanged++;
        pipeline.PipelineStateChanged += (_, _) => pipelineChanged++;
        pipeline.LlmStartupChanged += () => llmChanged++;
        var source = new SourceSelection(false, 0, null);

        await pipeline.StartAsync(source, CancellationToken.None);
        Assert.True(pipeline.IsRunning);
        Assert.Equal(source, pipeline.ActiveSource);

        control.SetState(llmStartupVisible: true);
        LlmStartupInfo? startup = pipeline.LlmStartup;
        Assert.NotNull(startup);
        Assert.Equal("loading", startup.Phase);
        await pipeline.CancelLlmStartupAsync(startup.Generation, CancellationToken.None);
        Assert.Null(pipeline.LlmStartup);

        await pipeline.StopAsync(CancellationToken.None);
        Assert.False(pipeline.IsRunning);
        Assert.Null(pipeline.ActiveSource);
        Assert.True(stateChanged >= 2);
        Assert.True(pipelineChanged >= 2);
        Assert.True(llmChanged >= 2);
    }

    [Fact]
    public void RuntimeSmokeProviders_ResolveThroughMicrosoftDependencyInjection()
    {
        using var control = new RuntimeSmokeControl();
        var services = new ServiceCollection();
        services.AddSingleton(control);
        services.AddSingleton<RuntimeSmokeUpdateService>();
        services.AddSingleton<RuntimeSmokeSetup>();
        services.AddSingleton<RuntimeSmokePipeline>();
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<RuntimeSmokeUpdateService>());
        Assert.NotNull(provider.GetRequiredService<RuntimeSmokeSetup>());
        Assert.NotNull(provider.GetRequiredService<RuntimeSmokePipeline>());
    }

    [Fact]
    public void DefaultAppAssembly_DoesNotContainRuntimeSmokeHarness()
    {
        Assert.Null(typeof(AppWallpaperStore).Assembly.GetType(
            "ReTran_App.Services.WhatsNewRuntimeSmoke.RuntimeSmokeControl"));
        Assert.Null(typeof(AppWallpaperStore).Assembly.GetType(
            "ReTran_App.Services.WhatsNewRuntimeSmoke.RuntimeSmokeUpdateService"));
        Assert.Null(typeof(AppWallpaperStore).Assembly.GetType(
            "ReTran_App.Services.WhatsNewRuntimeSmoke.RuntimeSmokeSetup"));
        Assert.Null(typeof(AppWallpaperStore).Assembly.GetType(
            "ReTran_App.Services.WhatsNewRuntimeSmoke.RuntimeSmokePipeline"));
    }

    [Fact]
    public void RuntimeSmokeStartup_IsOptInDebugOnlyAndStartsAfterServiceBuild()
    {
        string project = ReadRepoFile("ReTran.App", "ReTran.App.csproj");
        string program = ReadRepoFile("ReTran.App", "MauiProgram.cs");

        Assert.Contains("<Compile Remove=\"Services\\WhatsNewRuntimeSmoke\\**\\*.cs\" />", project);
        Assert.Contains("'$(RetranWhatsNewRuntimeSmoke)' == 'true' And '$(Configuration)' == 'Debug'", project);
        Assert.Contains("ConfigureWhatsNewRuntimeSmokeIfCompiled(builder.Services);", program);
        Assert.Contains("StartWhatsNewRuntimeSmokeIfCompiled(app);", program);
        Assert.True(
            program.IndexOf("MauiApp app = builder.Build();", StringComparison.Ordinal)
            < program.IndexOf("StartWhatsNewRuntimeSmokeIfCompiled(app);", StringComparison.Ordinal));
    }

    private static string ReadRepoFile(params string[] segments)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            string candidate = Path.Combine([directory.FullName, .. segments]);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
            directory = directory.Parent;
        }
        throw new FileNotFoundException($"Repository file not found: {Path.Combine(segments)}");
    }
}
