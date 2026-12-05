using System.Xml.Linq;

public class BrandAssetTests
{
    [Fact]
    public void MauiIcon_UsesFoldedABrandAssets()
    {
        string repositoryRoot = FindRepositoryRoot();
        string backgroundText = File.ReadAllText(Path.Combine(
            repositoryRoot, "ReTran.App", "Resources", "AppIcon", "appicon.svg"));
        string foregroundText = File.ReadAllText(Path.Combine(
            repositoryRoot, "ReTran.App", "Resources", "AppIcon", "appiconfg.svg"));
        string projectText = File.ReadAllText(Path.Combine(
            repositoryRoot, "ReTran.App", "ReTran.App.csproj"));

        XDocument background = XDocument.Parse(backgroundText);
        XDocument foreground = XDocument.Parse(foregroundText);
        XDocument project = XDocument.Parse(projectText);

        Assert.Equal("0 0 456 456", background.Root?.Attribute("viewBox")?.Value);
        Assert.Equal("0 0 456 456", foreground.Root?.Attribute("viewBox")?.Value);
        Assert.Contains("#07201E", backgroundText, StringComparison.Ordinal);
        Assert.Equal("#07201E", project.Descendants("MauiIcon").Single().Attribute("Color")?.Value);
        Assert.Contains("#EFEAD9", foregroundText, StringComparison.Ordinal);
        Assert.Contains("#FFB020", foregroundText, StringComparison.Ordinal);
        Assert.DoesNotContain(foreground.Descendants(), element => element.Name.LocalName == "text");
        Assert.DoesNotContain("#512BD4", foregroundText, StringComparison.Ordinal);
    }

    [Fact]
    public void Topbar_UsesSvgBrandMark_AndKeepsRunStatus()
    {
        string repositoryRoot = FindRepositoryRoot();
        string markup = File.ReadAllText(Path.Combine(
            repositoryRoot, "ReTran.UI", "Components", "Layout", "MainLayout.razor"));
        Assert.False(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.App", "Components", "Layout", "MainLayout.razor")),
            "The App must not retain a duplicate shell layout.");
        string css = File.ReadAllText(Path.Combine(
            repositoryRoot, "ReTran.UI", "vite-project", "src", "css", "deck.css"));
        const string brandSvg = "<svg class=\"rt-brand-mark\" viewBox=\"0 0 128 128\" aria-hidden=\"true\">";

        Assert.Contains(brandSvg, markup, StringComparison.Ordinal);
        Assert.True(markup.IndexOf(brandSvg, StringComparison.Ordinal) <
            markup.IndexOf("class=\"rt-brand-name\"", StringComparison.Ordinal));
        Assert.Matches(@"\.rt-brand-mark\s*\{[^}]*width:\s*22px;", css);
        Assert.Matches(@"\.rt-brand-mark\s*\{[^}]*height:\s*22px;", css);
        Assert.DoesNotContain(".rt-brand-mark i", css, StringComparison.Ordinal);
        Assert.DoesNotContain(".is-live .rt-brand-mark", css, StringComparison.Ordinal);
        Assert.Contains("deck.chip.live", markup, StringComparison.Ordinal);
        Assert.Contains("deck.chip.stopped", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void TrackedFrontendBuild_LivesInUiAndPreservesFixedAssetNames()
    {
        string repositoryRoot = FindRepositoryRoot();
        string assetsPath = Path.Combine(
            repositoryRoot, "ReTran.UI", "wwwroot", "build", "assets");

        string mainPath = Path.Combine(assetsPath, "main.js");
        string stylesPath = Path.Combine(assetsPath, "styles.css");
        Assert.True(File.Exists(mainPath), $"Missing tracked UI module: '{mainPath}'.");
        Assert.True(File.Exists(stylesPath), $"Missing tracked UI stylesheet: '{stylesPath}'.");
        Assert.Matches(@"export\s*\{", File.ReadAllText(mainPath));
        Assert.False(Directory.Exists(Path.Combine(repositoryRoot, "ReTran.App", "wwwroot", "build")),
            "The App must not retain a second tracked frontend build.");
    }

    [Fact]
    public void TrackedFrontendBuild_KeepsAppComponentUtilitiesAndHostFontUrls()
    {
        string repositoryRoot = FindRepositoryRoot();
        string stylesPath = Path.Combine(
            repositoryRoot, "ReTran.UI", "wwwroot", "build", "assets", "styles.css");

        Assert.True(File.Exists(stylesPath), $"Missing tracked UI stylesheet: '{stylesPath}'.");
        string css = File.ReadAllText(stylesPath);
        Assert.Contains(".bg-black\\/50", css, StringComparison.Ordinal);
        Assert.Contains("/fonts/be-vietnam-pro/be-vietnam-pro-400-vi.woff2", css, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.App", "wwwroot", "overlay-feed", "overlay.html")));
        Assert.True(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.App", "wwwroot", "fonts", "be-vietnam-pro",
            "be-vietnam-pro-400-vi.woff2")));
    }

    [Fact]
    public void HostIndex_LoadsOneSharedFrontendModuleFromUiStaticAssets()
    {
        string repositoryRoot = FindRepositoryRoot();
        string markup = File.ReadAllText(Path.Combine(
            repositoryRoot, "ReTran.App", "wwwroot", "index.html"));
        const string moduleUrl = "_content/ReTran.UI/build/assets/main.js";

        Assert.Contains("href=\"_content/ReTran.UI/build/assets/styles.css\"", markup, StringComparison.Ordinal);
        Assert.Contains($"type=\"module\" src=\"{moduleUrl}\"", markup, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(markup, moduleUrl));
        Assert.DoesNotContain("href=\"build/assets/styles.css\"", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("src=\"build/assets/main.js\"", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("ReTran.UI.styles.css", markup, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        for (int index = text.IndexOf(value, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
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
