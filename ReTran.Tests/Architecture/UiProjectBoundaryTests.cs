using System.Reflection;
using System.Xml.Linq;

public class UiProjectBoundaryTests
{
    private const string UiProjectRelativePath = "ReTran.UI/ReTran.UI.csproj";

    [Fact]
    public void UiProject_UsesPortableRazorClassLibraryContract()
    {
        string repositoryRoot = FindRepositoryRoot();
        string projectPath = Path.Combine(repositoryRoot, UiProjectRelativePath);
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
        string appProjectPath = Path.Combine(repositoryRoot, "ReTran.App", "ReTran.App.csproj");
        string uiProjectPath = Path.Combine(repositoryRoot, UiProjectRelativePath);
        XDocument appProject = LoadRequiredProject(appProjectPath);

        XElement uiReference = Assert.Single(appProject.Descendants("ProjectReference").Where(reference =>
            ReferencePath(appProjectPath, reference) == uiProjectPath));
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
        string uiProjectPath = Path.Combine(repositoryRoot, UiProjectRelativePath);
        XDocument uiProject = LoadRequiredProject(uiProjectPath);
        string[] references = uiProject.Descendants("ProjectReference")
            .Select(reference => ReferencePath(uiProjectPath, reference))
            .ToArray();

        Assert.DoesNotContain(Path.Combine(repositoryRoot, "ReTran.App", "ReTran.App.csproj"), references);
        Assert.DoesNotContain(Path.Combine(repositoryRoot, "ReTran.Core", "ReTran.Core.csproj"), references);
    }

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

    private static XDocument LoadRequiredProject(string projectPath)
    {
        Assert.True(File.Exists(projectPath), $"Required project is missing: '{projectPath}'.");
        return XDocument.Load(projectPath);
    }

    private static string ReferencePath(string projectPath, XElement reference)
    {
        string? include = reference.Attribute("Include")?.Value;
        Assert.False(string.IsNullOrWhiteSpace(include), "A ProjectReference must have an Include path.");
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(projectPath)!, include!));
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
