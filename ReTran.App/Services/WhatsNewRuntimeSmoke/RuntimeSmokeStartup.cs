using Microsoft.Extensions.DependencyInjection.Extensions;
using ReTran_App.Core;
using ReTran_App.Services.Setup;
using ReTran_App.Services.Update;
using ReTran_App.Services.WhatsNewRuntimeSmoke;

namespace ReTran_App;

public static partial class MauiProgram
{
    static partial void ConfigureWhatsNewRuntimeSmokeIfCompiled(IServiceCollection services)
    {
        string? controlPath = Environment.GetEnvironmentVariable("RETRAN_WHATSNEW_SMOKE_CONTROL");
        if (string.IsNullOrWhiteSpace(controlPath)) return;

        services.AddSingleton(new RuntimeSmokeControl(controlPath));
        services.AddSingleton<RuntimeSmokeUpdateService>();
        services.Replace(ServiceDescriptor.Singleton<IAppUpdateService>(
            provider => provider.GetRequiredService<RuntimeSmokeUpdateService>()));

        services.AddSingleton<RuntimeSmokeSetup>();
        services.Replace(ServiceDescriptor.Singleton<ISetupUi>(
            provider => provider.GetRequiredService<RuntimeSmokeSetup>()));
        services.Replace(ServiceDescriptor.Singleton<ISetupWizardUi>(
            provider => provider.GetRequiredService<RuntimeSmokeSetup>()));

        services.AddSingleton<RuntimeSmokePipeline>();
        services.Replace(ServiceDescriptor.Singleton<IPipelineControl>(
            provider => provider.GetRequiredService<RuntimeSmokePipeline>()));
        services.Replace(ServiceDescriptor.Singleton<IPipelineUi>(
            provider => provider.GetRequiredService<RuntimeSmokePipeline>()));
    }

    static partial void StartWhatsNewRuntimeSmokeIfCompiled(MauiApp app) =>
        app.Services.GetService<RuntimeSmokeControl>()?.Start(app.Services);
}
