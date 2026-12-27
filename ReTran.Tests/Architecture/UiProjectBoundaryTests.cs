using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.Setup;
using ReTran_App.Services.Update;

public class UiProjectBoundaryTests
{
    private const string UiProjectRelativePath = "ReTran.UI/ReTran.UI.csproj";
    private static readonly StringComparer ProjectPathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    [Fact]
    public void UiProject_UsesPortableRazorClassLibraryContract()
    {
        string repositoryRoot = FindRepositoryRoot();
        string projectPath = CanonicalPath(repositoryRoot, UiProjectRelativePath);
        XDocument project = LoadRequiredProject(projectPath);

        Assert.Equal("Microsoft.NET.Sdk.Razor", project.Root?.Attribute("Sdk")?.Value);
        Assert.Equal("net10.0", project.Descendants("TargetFramework").Single().Value);
        Assert.DoesNotContain(project.Descendants("UseMaui"),
            element => string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(project.Descendants("StaticWebAssetBasePath"),
            element => element.Value.Trim() == "/");
    }

    [Fact]
    public void AppProjectAndAssembly_ReferenceUiAsARealAssembly()
    {
        string repositoryRoot = FindRepositoryRoot();
        string appProjectPath = CanonicalPath(repositoryRoot, "ReTran.App", "ReTran.App.csproj");
        string uiProjectPath = CanonicalPath(repositoryRoot, UiProjectRelativePath);
        XDocument appProject = LoadRequiredProject(appProjectPath);

        XElement uiReference = Assert.Single(appProject.Descendants("ProjectReference").Where(reference =>
            ProjectPathComparer.Equals(ReferencePath(appProjectPath, reference), uiProjectPath)));
        Assert.False(string.Equals(
            uiReference.Element("ReferenceOutputAssembly")?.Value.Trim(),
            "false",
            StringComparison.OrdinalIgnoreCase));

        Assembly appAssembly = typeof(ReTran_App.MauiProgram).Assembly;
        Assert.Contains(appAssembly.GetReferencedAssemblies(),
            assemblyName => assemblyName.Name == "ReTran.UI");
    }

    [Fact]
    public void UiProject_DoesNotReferenceAppOrCore()
    {
        string repositoryRoot = FindRepositoryRoot();
        string uiProjectPath = CanonicalPath(repositoryRoot, UiProjectRelativePath);
        XDocument uiProject = LoadRequiredProject(uiProjectPath);
        string[] references = uiProject.Descendants("ProjectReference")
            .Select(reference => ReferencePath(uiProjectPath, reference))
            .ToArray();
        string appProjectPath = CanonicalPath(repositoryRoot, "ReTran.App", "ReTran.App.csproj");
        string coreProjectPath = CanonicalPath(repositoryRoot, "ReTran.Core", "ReTran.Core.csproj");

        Assert.DoesNotContain(references,
            reference => ProjectPathComparer.Equals(reference, appProjectPath));
        Assert.DoesNotContain(references,
            reference => ProjectPathComparer.Equals(reference, coreProjectPath));
    }

    [Fact]
    public void ShellComponents_AreOwnedOnlyByUi()
    {
        string repositoryRoot = FindRepositoryRoot();
        Assembly uiAssembly = typeof(ReTran.UI.UiAssembly).Assembly;
        Assembly appAssembly = typeof(ReTran_App.MauiProgram).Assembly;
        (string TypeName, string RelativePath)[] shell =
        [
            ("ReTran_App.Components.Routes", "Components/Routes.razor"),
            ("ReTran_App.Components.Layout.MainLayout", "Components/Layout/MainLayout.razor"),
            ("ReTran_App.Components.Pages.NotFound", "Components/Pages/NotFound.razor"),
        ];

        foreach ((string typeName, string relativePath) in shell)
        {
            Type uiType = RequireUiType(typeName);
            Assert.Equal(uiAssembly, uiType.Assembly);
            Assert.Null(appAssembly.GetType(typeName, throwOnError: false));
            Assert.True(File.Exists(CanonicalPath(repositoryRoot, "ReTran.UI", relativePath)));
            Assert.False(File.Exists(CanonicalPath(repositoryRoot, "ReTran.App", relativePath)),
                $"The App must not retain duplicate shell source '{relativePath}'.");
        }

        Assert.False(File.Exists(CanonicalPath(
            repositoryRoot, "ReTran.App", "Components", "_Imports.razor")),
            "Transitional App Razor imports must leave with the final App components.");
    }

#pragma warning disable BL0006 // Test-only inspection of the Router's actual render parameters.
    [Fact]
    public void Routes_ScansOnlyUiAssemblyAndUsesUiNotFoundPage()
    {
        Type routesType = RequireUiType("ReTran_App.Components.Routes");
        var routes = Assert.IsAssignableFrom<IComponent>(Activator.CreateInstance(routesType));
        RenderTreeFrame[] frames = RenderFrames(routes);
        int routerIndex = Array.FindIndex(frames, frame =>
            frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(Router));
        Assert.True(routerIndex >= 0, "Routes must render the Blazor Router.");

        Dictionary<string, object> parameters = frames
            .Skip(routerIndex + 1)
            .TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute)
            .ToDictionary(frame => frame.AttributeName, frame => frame.AttributeValue);
        Assembly uiAssembly = typeof(ReTran.UI.UiAssembly).Assembly;

        Assert.Same(uiAssembly, parameters["AppAssembly"]);
        Assert.False(parameters.ContainsKey("AdditionalAssemblies"),
            "The final Router must not retain transitional assembly scanning.");
        Assert.Same(
            RequireUiType("ReTran_App.Components.Pages.NotFound"),
            parameters["NotFoundPage"]);
    }
#pragma warning restore BL0006

    [Fact]
    public void MainPage_RootComponent_UsesUiRoutesAssembly()
    {
        string projectRoot = FindRepositoryRoot();
        XDocument page = XDocument.Load(CanonicalPath(projectRoot, "ReTran.App", "MainPage.xaml"));
        XElement? root = page.Root;
        Assert.NotNull(root);
        XElement rootComponent = Assert.Single(root!.Descendants(),
            element => element.Name.LocalName == "RootComponent");

        Assert.Equal(
            "clr-namespace:ReTran_App.Components;assembly=ReTran.UI",
            root.Attribute(XNamespace.Xmlns + "components")?.Value);
        Assert.Equal("#app", rootComponent.Attribute("Selector")?.Value);
        Assert.Equal("{x:Type components:Routes}", rootComponent.Attribute("ComponentType")?.Value);
    }

    [Fact]
    public void UiPages_KeepHomeSettingsAndNotFoundRoutes()
    {
        Assert.Equal("/", typeof(ReTran_App.Components.Pages.Home)
            .GetCustomAttribute<RouteAttribute>()?.Template);
        Assert.Equal("/settings", typeof(ReTran_App.Components.Pages.Settings)
            .GetCustomAttribute<RouteAttribute>()?.Template);

        Type notFound = RequireUiType("ReTran_App.Components.Pages.NotFound");
        Assert.Equal("/not-found", notFound.GetCustomAttribute<RouteAttribute>()?.Template);
        Assert.Equal(
            RequireUiType("ReTran_App.Components.Layout.MainLayout"),
            notFound.GetCustomAttribute<LayoutAttribute>()?.LayoutType);
    }

    [Fact]
    public void MainLayout_InjectsOnlyUiServicesAndPortableContracts()
    {
        Type layout = RequireUiType("ReTran_App.Components.Layout.MainLayout");
        Type[] injected = layout
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(property => property.GetCustomAttribute<InjectAttribute>() is not null)
            .Select(property => property.PropertyType)
            .OrderBy(type => type.FullName)
            .ToArray();
        Type[] expected =
        [
            typeof(I18nService), typeof(IPipelineUi), typeof(IJSRuntime),
            typeof(IUpdateUi), typeof(JsInteropService), typeof(ToastService), typeof(NavigationManager),
            typeof(IAppSettingsStore), typeof(IWallpaperStore), typeof(IWhatsNewUi), typeof(ISetupWizardUi),
        ];

        Assert.Equal(expected.Select(type => type.FullName).Order().ToArray(),
            injected.Select(type => type.FullName).ToArray());
        Assert.All(injected, type => Assert.NotEqual(typeof(ReTran_App.MauiProgram).Assembly, type.Assembly));
    }

#pragma warning disable BL0006 // Test-only shell render-tree and lifecycle inspection.
    [Fact]
    public void MainLayout_RuntimeSmoke_OpensSettingsModalAndProfilesDrawerAndKeepsGlobalModals()
    {
        Type layoutType = RequireUiType("ReTran_App.Components.Layout.MainLayout");
        var layout = Assert.IsAssignableFrom<IComponent>(Activator.CreateInstance(layoutType));
        SetInjected(layout, new I18nService());
        SetInjected<IPipelineUi>(layout, CreateRenderOnlyPipelineController());
        SetInjected<IUpdateUi>(layout, new ShellUpdateUi());

        RenderTreeFrame[] initial = RenderFrames(layout);
        string[] globalComponents =
        [
            "ReTran_App.Components.Shared.UpdateModal",
            "ReTran_App.Components.Shared.SetupModal",
            "ReTran_App.Components.Shared.LlmStartupModal",
            "ReTran_App.Components.Shared.SettingsModal",
            "ReTran_App.Components.Shared.WhatsNewModal",
            "ReTran_App.Components.Shared.ProfilesPanel",
        ];
        foreach (string componentName in globalComponents)
        {
            Assert.Contains(initial, frame => frame.FrameType == RenderTreeFrameType.Component &&
                frame.ComponentType.FullName == componentName);
        }

        InvokePrivate(layout, "OpenSettings");
        RenderTreeFrame[] settingsOpen = RenderFrames(layout);
        Assert.True(GetField<bool>(layout, "_settingsOpen"));
        Assert.False(GetField<bool>(layout, "_profilesOpen"));
        SettingsComponentFrame settings = SettingsModalContract.FindComponent(
            settingsOpen, "ReTran_App.Components.Shared.SettingsModal");
        Assert.Equal(true, settings.Attributes["Open"]);
        Assert.NotNull(settings.Attributes["ChildContent"]);

        InvokePrivate(layout, "OpenProfiles");
        RenderTreeFrame[] profilesOpen = RenderFrames(layout);
        Assert.False(GetField<bool>(layout, "_settingsOpen"));
        Assert.True(GetField<bool>(layout, "_profilesOpen"));
        Assert.Equal("rt-sheet open", ElementClass(profilesOpen, "profiles-sheet"));
    }

    [Fact]
    public void NotFound_RuntimeSmoke_RendersLocalizedContentAtExistingRoute()
    {
        Type pageType = RequireUiType("ReTran_App.Components.Pages.NotFound");
        var page = Assert.IsAssignableFrom<IComponent>(Activator.CreateInstance(pageType));
        var localization = new I18nService();
        SetInjected(page, localization);

        RenderTreeFrame[] frames = RenderFrames(page);

        Assert.Equal("/not-found", pageType.GetCustomAttribute<RouteAttribute>()?.Template);
        Assert.Contains(frames, frame => frame.FrameType == RenderTreeFrameType.Text &&
            frame.TextContent == localization["notfound.title"]);
        Assert.Contains(frames, frame => frame.FrameType == RenderTreeFrameType.Text &&
            frame.TextContent == localization["notfound.body"]);
    }
#pragma warning restore BL0006

    [Fact]
    public void UiAssemblyMarker_ExistsInReTranUiAssembly()
    {
        Type? marker = Type.GetType("ReTran.UI.UiAssembly, ReTran.UI");

        Assert.NotNull(marker);
        Assert.Equal("ReTran.UI", marker!.Assembly.GetName().Name);
    }

    [Fact]
    public void UiAssembly_DoesNotReferenceAppOrCore()
    {
        Type? marker = Type.GetType("ReTran.UI.UiAssembly, ReTran.UI");

        Assert.NotNull(marker);
        AssemblyName[] references = marker!.Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(references, assemblyName => assemblyName.Name == "ReTran.App");
        Assert.DoesNotContain(references, assemblyName => assemblyName.Name == "ReTran.Core");
    }

    [Fact]
    public void LlmStartupSlice_IsOwnedByUiWithoutMovingPipelineController()
    {
        string repositoryRoot = FindRepositoryRoot();
        Assembly uiAssembly = typeof(ReTran.UI.UiAssembly).Assembly;
        Assembly appAssembly = typeof(ReTran_App.MauiProgram).Assembly;

        Assert.Equal(uiAssembly, typeof(ReTran_App.Core.IPipelineUi).Assembly);
        Assert.Equal(uiAssembly, typeof(ReTran_App.Core.LlmStartupInfo).Assembly);
        Assert.Equal(uiAssembly, typeof(ReTran_App.Core.LlmStartupModalState).Assembly);
        Assert.Equal(uiAssembly, typeof(ReTran_App.Components.Shared.LlmStartupModal).Assembly);
        Assert.Equal(appAssembly, typeof(ReTran_App.Core.PipelineController).Assembly);
        Assert.True(typeof(ReTran_App.Core.IPipelineUi)
            .IsAssignableFrom(typeof(ReTran_App.Core.PipelineController)));
        Assert.True(File.Exists(CanonicalPath(
            repositoryRoot, "ReTran.UI", "Components", "Shared", "LlmStartupModal.razor")));
        Assert.False(File.Exists(CanonicalPath(
            repositoryRoot, "ReTran.App", "Components", "Shared", "LlmStartupModal.razor")));
    }

    [Fact]
    public void PipelineUiContract_KeepsLlmStartupHomeAndSettingsMethods()
    {
        Type contract = typeof(ReTran_App.Core.IPipelineUi);
        string[] properties = contract.GetProperties().Select(property => property.Name).Order().ToArray();
        string[] events = contract.GetEvents().Select(@event => @event.Name).Order().ToArray();
        MethodInfo[] methods = contract.GetMethods().Where(method => !method.IsSpecialName).ToArray();

        Assert.Equal(["LlmStartup"], properties);
        Assert.Equal(["LlmStartupChanged"], events);
        Assert.Contains(typeof(ReTran_App.Core.IPipelineControl), contract.GetInterfaces());
        Assert.Equal(
            [
                "ApplyOcrPairIfIdleAsync", "CancelLlmStartupAsync", "CheckLlmRuntimeAsync",
                "DownloadLlmModelAsync", "DownloadLlmRuntimeAsync", "DownloadOcrModelAsync",
                "GetLlmRuntimeStatusAsync", "GetLlmServerStatusAsync", "GetOcrConfigSchemaAsync",
                "IsLlmComponentMissing", "IsOcrModelMissing", "ListLlmModelsAsync",
                "ListOcrModelsAsync", "SetLlmModelAsync", "SetOcrConfigAsync",
            ],
            methods.Select(method => method.Name).Order().ToArray());
        MethodInfo cancel = Assert.Single(methods, method => method.Name == "CancelLlmStartupAsync");
        Assert.Equal(typeof(Task), cancel.ReturnType);
        Assert.Equal(
            [typeof(long), typeof(CancellationToken)],
            cancel.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
        Assert.Equal(
            typeof(ReTran_App.Core.LlmStartupInfo),
            contract.GetProperty("LlmStartup")?.PropertyType);
    }

    private static PipelineController CreateRenderOnlyPipelineController()
    {
        PipelineController controller = (PipelineController)RuntimeHelpers.GetUninitializedObject(
            typeof(PipelineController));
        BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(PipelineController).GetField("_runtimeGate", flags)!.SetValue(controller, new());
        typeof(PipelineController).GetField("_runtime", flags)!.SetValue(controller,
            new PipelineRuntimeSnapshot(PipelineRuntimePhase.Stopped, false, null, null, null));
        return controller;
    }

    private static Type RequireUiType(string typeName)
    {
        Type? type = Type.GetType($"{typeName}, ReTran.UI", throwOnError: false);
        Assert.NotNull(type);
        return type!;
    }

    private static RenderTreeFrame[] RenderFrames(IComponent component)
    {
        MethodInfo? buildRenderTree = component.GetType().GetMethod(
            "BuildRenderTree",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        Assert.NotNull(buildRenderTree);
        var builder = new RenderTreeBuilder();
        buildRenderTree!.Invoke(component, [builder]);
        ArrayRange<RenderTreeFrame> frameRange = builder.GetFrames();
        return frameRange.Array.Take(frameRange.Count).ToArray();
    }

    private static void SetInjected<TContract>(IComponent component, TContract value)
        where TContract : class
    {
        PropertyInfo property = Assert.Single(component.GetType()
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(candidate => candidate.PropertyType == typeof(TContract) &&
                candidate.GetCustomAttribute<InjectAttribute>() is not null));
        property.SetValue(component, value);
    }

    private static void InvokePrivate(IComponent component, string methodName)
    {
        MethodInfo method = component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .SingleOrDefault(candidate => candidate.Name == methodName && candidate.GetParameters().Length == 0)
            ?? throw new MissingMethodException(component.GetType().Name, methodName);
        method.Invoke(component, null);
    }

    private static T GetField<T>(IComponent component, string fieldName) =>
        (T)(component.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(component) ?? throw new MissingFieldException(component.GetType().Name, fieldName));

    private static string? ElementClass(RenderTreeFrame[] frames, string id)
    {
        for (int index = 0; index < frames.Length; index++)
        {
            if (frames[index].FrameType != RenderTreeFrameType.Element) continue;
            string? elementId = null;
            string? elementClass = null;
            for (int attributeIndex = index + 1;
                 attributeIndex < frames.Length &&
                 frames[attributeIndex].FrameType == RenderTreeFrameType.Attribute;
                 attributeIndex++)
            {
                if (frames[attributeIndex].AttributeName == "id")
                    elementId = frames[attributeIndex].AttributeValue as string;
                if (frames[attributeIndex].AttributeName == "class")
                    elementClass = frames[attributeIndex].AttributeValue as string;
            }
            if (elementId == id) return elementClass;
        }
        return null;
    }

    private sealed class ShellUpdateUi : IUpdateUi
    {
        public string Version => "1.2.3";
        public bool FeatureEnabled => true;
        public UpdateReleaseInfo? AvailableRelease => null;
        public bool UpdateInProgress => false;
        public bool IsFinalizing => false;
        public int DownloadPercent => 0;
        public event Action? StateChanged { add { } remove { } }
        public event Action<UpdateReleaseInfo>? UpdateFound { add { } remove { } }
        public event Action? Changed { add { } remove { } }
        public event Action<UpdateError>? Failed { add { } remove { } }
        public event Action? Cancelled { add { } remove { } }
        public Task<UpdateCheckResult> CheckOnceAsync() =>
            Task.FromResult(UpdateCheckResult.AlreadyLatest);
        public Task StartAvailableUpdate() => Task.CompletedTask;
        public void CancelUpdate() { }
    }

    private static XDocument LoadRequiredProject(string projectPath)
    {
        Assert.True(File.Exists(projectPath), $"Required project is missing: '{projectPath}'.");
        return XDocument.Load(projectPath);
    }

    private static string ReferencePath(string projectPath, XElement reference)
    {
        string? include = reference.Attribute("Include")?.Value;
        Assert.False(string.IsNullOrWhiteSpace(include), "A ProjectReference must have an Include path.");
        return CanonicalPath(Path.GetDirectoryName(projectPath)!, include!);
    }

    private static string CanonicalPath(params string[] pathSegments)
    {
        return Path.GetFullPath(Path.Combine(pathSegments));
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ReTran Project.slnx")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException(
            $"Could not find 'ReTran Project.slnx' above '{AppContext.BaseDirectory}'.");
    }
}
