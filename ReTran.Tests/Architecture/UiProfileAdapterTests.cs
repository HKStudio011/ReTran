using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;
using ReTran_App;
using ReTran_App.Components.Shared;
using ReTran_App.Data;
using ReTran_App.Services;
using Dispatcher = Microsoft.AspNetCore.Components.Dispatcher;

public class UiProfileAdapterTests
{
    [Fact]
    public void ProfilesSlice_IsOwnedByUiWithAppStoreAndFileAdapter()
    {
        string repositoryRoot = FindRepositoryRoot();
        Assembly uiAssembly = typeof(ReTran.UI.UiAssembly).Assembly;
        Assembly appAssembly = typeof(MauiProgram).Assembly;

        Assert.Equal(uiAssembly, typeof(IProfileStore).Assembly);
        Assert.Equal(uiAssembly, typeof(IProfileFileAdapter).Assembly);
        Assert.Equal(uiAssembly, typeof(ProfileContextInfo).Assembly);
        Assert.Equal(uiAssembly, typeof(ProfileEntryInfo).Assembly);
        Assert.Equal(uiAssembly, typeof(ProfileImportResult).Assembly);
        Assert.Equal(uiAssembly, typeof(ProfilesPanel).Assembly);
        Assert.Equal(appAssembly, typeof(ProfileStore).Assembly);
        Assert.Equal(appAssembly, typeof(MauiProfileFileAdapter).Assembly);
        Assert.True(typeof(IProfileStore).IsAssignableFrom(typeof(ProfileStore)));
        Assert.True(typeof(IProfileFileAdapter).IsAssignableFrom(typeof(MauiProfileFileAdapter)));
        Assert.True(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.UI", "Components", "Shared", "ProfilesPanel.razor")));
        Assert.False(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.App", "Components", "Shared", "ProfilesPanel.razor")));
    }

    [Fact]
    public void ProfileContracts_ExposeSevenStoreMethodsAndNoHostTypes()
    {
        Assert.Equal(
            new[]
            {
                "DeleteContextAsync", "DeleteEntryAsync", "ExportAsync", "GetContextsAsync",
                "GetEntriesAsync", "ImportAsync", "UpdateEntryAsync",
            },
            typeof(IProfileStore).GetMethods().Select(method => method.Name).Order().ToArray());
        Assert.Equal(
            new[] { "OpenExportFolder", "PickImportJsonAsync", "WriteExportAsync" },
            typeof(IProfileFileAdapter).GetMethods().Select(method => method.Name).Order().ToArray());

        AssertPortableContract(typeof(IProfileStore));
        AssertPortableContract(typeof(IProfileFileAdapter));
        AssertPortableContract(typeof(ProfileContextInfo));
        AssertPortableContract(typeof(ProfileEntryInfo));
        AssertPortableContract(typeof(ProfileImportResult));
    }

    [Fact]
    public async Task MauiProfileRegistrations_ForwardTheSameStoreSingleton()
    {
        DbContextOptions<RetranDbContext> options = new DbContextOptionsBuilder<RetranDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        var db = new RetranDbContext(options);
        var services = new ServiceCollection();
        services.AddSingleton(db);

        MauiProgram.AddProfileServices(services);

        await using ServiceProvider provider = services.BuildServiceProvider();
        var concrete = provider.GetRequiredService<ProfileStore>();
        Assert.Same(concrete, provider.GetRequiredService<IProfileStore>());
        Assert.Same(concrete, provider.GetRequiredService<IProfileStore>());
        Assert.IsType<MauiProfileFileAdapter>(provider.GetRequiredService<IProfileFileAdapter>());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ProfileStore));
    }

    [Fact]
    public async Task ProfilesPanel_RuntimeWorkflow_UsesIsolatedStoreAndAppFileAdapter()
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-profile-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string dbPath = Path.Combine(root, "profiles.db");
            DbContextOptions<RetranDbContext> options = new DbContextOptionsBuilder<RetranDbContext>()
                .UseSqlite($"Data Source={dbPath};Pooling=False")
                .Options;
            await using var db = new RetranDbContext(options);
            await db.Database.MigrateAsync();
            var cache = new TranslationCache(db);
            await cache.PutAsync("a.exe", "en", "vi",
                new[] { ("hello", "xin chào"), ("world", "thế giới") }, CancellationToken.None);
            await cache.PutAsync("b.exe", "en", "vi",
                new[] { ("other", "khác") }, CancellationToken.None);

            const string importJson = """
                {"version":1,"entries":[
                    {"context":"a.exe","src":"en","dst":"vi","text":"imported","translated":"đã nhập"},
                    {"context":"screen:0","src":"ja","dst":"vi","text":"こんにちは","translated":"chào"}
                ]}
                """;
            string importPath = Path.Combine(root, "import.json");
            await File.WriteAllTextAsync(importPath, importJson, Encoding.UTF8);
            string exportDirectory = Path.Combine(root, "exports");
            PickOptions? pickOptions = null;
            System.Diagnostics.ProcessStartInfo? started = null;
            var files = new MauiProfileFileAdapter(
                options =>
                {
                    pickOptions = options;
                    return Task.FromResult<FileResult?>(new FileResult(importPath));
                },
                exportDirectory,
                info => started = info);
            var store = new ProfileStore(db);
            var localization = new I18nService();
            localization.Set("en");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(localization);
            services.AddSingleton<ToastService>();
            services.AddSingleton<IProfileStore>(store);
            services.AddSingleton<IProfileFileAdapter>(files);
            await using ServiceProvider provider = services.BuildServiceProvider();
            using var renderer = new ProfileTestRenderer(
                provider, provider.GetRequiredService<ILoggerFactory>());
            ProfilesPanel panel = await renderer.RenderAsync<ProfilesPanel>();

            await WaitUntilAsync(renderer, panel, "_contexts", (IReadOnlyList<ProfileContextInfo>? contexts) =>
                contexts is { Count: 2 });
            var contexts = GetField<IReadOnlyList<ProfileContextInfo>>(panel, "_contexts");
            Assert.Equal(new[] { "a.exe", "b.exe" }, contexts.Select(context => context.Context));

            await renderer.Dispatcher.InvokeAsync(() => SetField(panel, "_search", "hello"));
            await InvokePanelAsync(renderer, panel, "LoadEntriesAsync");
            ProfileEntryInfo entry = Assert.Single(
                GetField<IReadOnlyList<ProfileEntryInfo>>(panel, "_entries"));
            string rowKey = "a.exe\u001fhello\u001fen\u001fvi";
            await renderer.Dispatcher.InvokeAsync(() =>
                GetField<Dictionary<string, string>>(panel, "_edit")[rowKey] = "đã sửa");
            await InvokePanelAsync(renderer, panel, "SaveEntryAsync", entry);
            Assert.Equal("đã sửa", Assert.Single(
                await store.GetEntriesAsync("a.exe", "hello", 10, CancellationToken.None)).Translated);

            await InvokePanelAsync(renderer, panel, "ExportAsync");
            string exportPath = GetField<string>(panel, "_lastExportPath");
            Assert.Equal(exportDirectory, Path.GetDirectoryName(exportPath));
            using (JsonDocument export = JsonDocument.Parse(await File.ReadAllTextAsync(exportPath)))
            {
                JsonElement[] rows = export.RootElement.GetProperty("entries").EnumerateArray().ToArray();
                Assert.Equal(2, rows.Length);
                Assert.All(rows, row => Assert.Equal("a.exe", row.GetProperty("context").GetString()));
            }
            await InvokePanelAsync(renderer, panel, "OpenExportFolder");
            Assert.NotNull(started);
            Assert.Equal("explorer.exe", started!.FileName);
            Assert.Equal($"/select,\"{exportPath}\"", started.Arguments);
            Assert.True(started.UseShellExecute);

            await InvokePanelAsync(renderer, panel, "ImportAsync");
            Assert.Equal(localization["profiles.import"], pickOptions?.PickerTitle);
            Assert.Equal(3, (await store.GetContextsAsync(CancellationToken.None))
                .Single(context => context.Context == "a.exe").Count);
            Assert.Equal("chào", Assert.Single(
                await store.GetEntriesAsync("screen:0", null, 10, CancellationToken.None)).Translated);

            await renderer.Dispatcher.InvokeAsync(() => SetField(panel, "_search", string.Empty));
            await InvokePanelAsync(renderer, panel, "LoadEntriesAsync");
            ProfileEntryInfo imported = Assert.Single(
                GetField<IReadOnlyList<ProfileEntryInfo>>(panel, "_entries")
                    .Where(row => row.Text == "imported"));
            await InvokePanelAsync(renderer, panel, "RequestDeleteEntryAsync", imported);
            await InvokePanelAsync(renderer, panel, "RequestDeleteEntryAsync", imported);
            Assert.Empty(await store.GetEntriesAsync("a.exe", "imported", 10, CancellationToken.None));

            await InvokePanelAsync(renderer, panel, "RequestDeleteContextAsync");
            await InvokePanelAsync(renderer, panel, "RequestDeleteContextAsync");
            Assert.Equal(new[] { "b.exe", "screen:0" },
                (await store.GetContextsAsync(CancellationToken.None)).Select(context => context.Context));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void AssertPortableContract(Type contract)
    {
        IEnumerable<Type> exposed = contract.IsInterface
            ? contract.GetMethods().SelectMany(method =>
                new[] { method.ReturnType }.Concat(method.GetParameters().Select(parameter => parameter.ParameterType)))
            : contract.GetProperties().Select(property => property.PropertyType);
        foreach (Type type in exposed.SelectMany(ExpandType))
        {
            Assert.False(IsHostType(type), $"Contract '{contract}' exposes host type '{type}'.");
        }
    }

    private static IEnumerable<Type> ExpandType(Type type)
    {
        yield return type;
        foreach (Type argument in type.GetGenericArguments())
        foreach (Type expanded in ExpandType(argument))
            yield return expanded;
    }

    private static bool IsHostType(Type type) =>
        type.Namespace?.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) == true
        || type.Namespace?.StartsWith("Microsoft.Maui", StringComparison.Ordinal) == true
        || type.Namespace?.StartsWith("System.Diagnostics", StringComparison.Ordinal) == true
        || type.Namespace == "ReTran_App.Data";

    private static async Task InvokePanelAsync(
        ProfileTestRenderer renderer, ProfilesPanel panel, string name, params object?[] args)
    {
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            MethodInfo method = typeof(ProfilesPanel).GetMethod(
                name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(typeof(ProfilesPanel).Name, name);
            if (method.Invoke(panel, args) is Task task) await task;
        });
    }

    private static T GetField<T>(ProfilesPanel panel, string name) =>
        (T)(typeof(ProfilesPanel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(panel) ?? throw new MissingFieldException(typeof(ProfilesPanel).Name, name));

    private static void SetField(ProfilesPanel panel, string name, object? value) =>
        typeof(ProfilesPanel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(panel, value);

    private static async Task WaitUntilAsync<T>(
        ProfileTestRenderer renderer, ProfilesPanel panel, string field, Func<T, bool> predicate)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            bool ready = await renderer.Dispatcher.InvokeAsync(() =>
            {
                object? value = typeof(ProfilesPanel)
                    .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(panel);
                return value is T typed && predicate(typed);
            });
            if (ready) return;
            await Task.Delay(10);
        }

        throw new TimeoutException($"ProfilesPanel field '{field}' did not reach the expected state.");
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

        throw new DirectoryNotFoundException("Could not find the ReTran solution above the test output.");
    }

#pragma warning disable BL0006 // Test-only renderer for real component lifecycle and event dispatch.
    private sealed class ProfileTestRenderer(IServiceProvider services, ILoggerFactory loggerFactory)
        : Renderer(services, loggerFactory)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task<TComponent> RenderAsync<TComponent>() where TComponent : IComponent =>
            Dispatcher.InvokeAsync(async () =>
            {
                var component = (TComponent)InstantiateComponent(typeof(TComponent));
                await RenderRootComponentAsync(AssignRootComponentId(component), ParameterView.Empty);
                return component;
            });

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

        protected override void HandleException(Exception exception) =>
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
#pragma warning restore BL0006
}
