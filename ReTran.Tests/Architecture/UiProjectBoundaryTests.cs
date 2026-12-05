using System.Reflection;
using System.Xml.Linq;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Routing;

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

#pragma warning disable BL0006 // Test-only inspection of the Router's actual render parameters.
    [Fact]
    public void Routes_ScansAppAndUiAssembliesDuringTransition()
    {
        var routes = new ReTran_App.Components.Routes();
        MethodInfo? buildRenderTree = routes.GetType().GetMethod(
            "BuildRenderTree",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        Assert.NotNull(buildRenderTree);

        var builder = new RenderTreeBuilder();
        buildRenderTree!.Invoke(routes, [builder]);
        ArrayRange<RenderTreeFrame> frameRange = builder.GetFrames();
        RenderTreeFrame[] frames = frameRange.Array.Take(frameRange.Count).ToArray();
        int routerIndex = Array.FindIndex(frames, frame =>
            frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == typeof(Router));
        Assert.True(routerIndex >= 0, "Routes must render the Blazor Router.");

        Dictionary<string, object> parameters = frames
            .Skip(routerIndex + 1)
            .TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute)
            .ToDictionary(frame => frame.AttributeName, frame => frame.AttributeValue);
        Assembly appAssembly = typeof(ReTran_App.MauiProgram).Assembly;
        Assembly uiAssembly = typeof(ReTran.UI.UiAssembly).Assembly;

        Assert.Same(appAssembly, parameters["AppAssembly"]);
        Assert.True(
            parameters.TryGetValue("AdditionalAssemblies", out object? additionalAssembliesValue),
            "Router must scan ReTran.UI through AdditionalAssemblies during the transition.");
        IEnumerable<Assembly> additionalAssemblies =
            Assert.IsAssignableFrom<IEnumerable<Assembly>>(additionalAssembliesValue);
        Assert.Same(uiAssembly, Assert.Single(additionalAssemblies));

        Assert.Contains(appAssembly.GetReferencedAssemblies(),
            assemblyName => assemblyName.Name == uiAssembly.GetName().Name);
        Assert.DoesNotContain(uiAssembly.GetReferencedAssemblies(),
            assemblyName => assemblyName.Name == appAssembly.GetName().Name ||
                assemblyName.Name == "ReTran.Core");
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
