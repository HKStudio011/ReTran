using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using ReTran_App.Services;

#pragma warning disable BL0006 // Test-only render-tree inspection.
public class SettingsModalStateTests
{
    [Fact]
    public async Task SettingsModal_EscapeAndBackdrop_InvokeTheSameClosedCallback()
    {
        Type modalType = SettingsModalContract.RequireUiType("ReTran_App.Components.Shared.SettingsModal");
        IComponent modal = SettingsModalContract.CreateComponent(modalType);
        var closed = 0;
        modalType.GetProperty("Open")!.SetValue(modal, true);
        modalType.GetProperty("Closed")!.SetValue(modal,
            EventCallback.Factory.Create(new object(), (Action)(() => closed++)));

        SettingsElementFrame backdrop = SettingsModalContract.FindElement(
            SettingsModalContract.RenderFrames(modal),
            attributes => SettingsModalContract.HasClass(attributes, "rt-backdrop"));
        await SettingsModalContract.InvokeHandlerAsync(
            backdrop.Attributes["onclick"], new MouseEventArgs());
        Assert.Equal(1, closed);

        SettingsElementFrame dialog = SettingsModalContract.FindElement(
            SettingsModalContract.RenderFrames(modal),
            attributes => Equals(attributes.GetValueOrDefault("role"), "dialog"));
        Assert.True(SettingsModalContract.HasClass(dialog.Attributes, "rt-settings-modal"));
        Assert.Equal("true", dialog.Attributes.GetValueOrDefault("aria-modal")?.ToString());
        await SettingsModalContract.InvokeHandlerAsync(
            dialog.Attributes["onkeydown"], new KeyboardEventArgs { Key = "Escape" });
        Assert.Equal(2, closed);
    }

    [Fact]
    public async Task SettingsModal_ArrowKeyOnTablist_ChangesOnlyTheActiveSection()
    {
        Type modalType = SettingsModalContract.RequireUiType("ReTran_App.Components.Shared.SettingsModal");
        Type sectionType = SettingsModalContract.SectionType;
        IComponent modal = SettingsModalContract.CreateComponent(modalType);
        object? selected = null;
        modalType.GetProperty("Open")!.SetValue(modal, true);
        modalType.GetProperty("ActiveSection")!.SetValue(modal, Enum.Parse(sectionType, "Translation"));
        PropertyInfo changed = modalType.GetProperty("ActiveSectionChanged")!;
        changed.SetValue(modal, SettingsModalContract.CreateEventCallback(
            changed.PropertyType, sectionType, value => selected = value));

        SettingsElementFrame tablist = SettingsModalContract.FindElement(
            SettingsModalContract.RenderFrames(modal),
            attributes => Equals(attributes.GetValueOrDefault("role"), "tablist"));
        await SettingsModalContract.InvokeHandlerAsync(
            tablist.Attributes["onkeydown"], new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.NotNull(selected);
        Assert.Equal("Ocr", Enum.GetName(sectionType, selected!));
    }

    [Fact]
    public void SettingsModal_Open_RendersFiveTabsAndOneChildStateOwner()
    {
        Type modalType = SettingsModalContract.RequireUiType("ReTran_App.Components.Shared.SettingsModal");
        IComponent modal = SettingsModalContract.CreateComponent(modalType);
        modalType.GetProperty("Open")!.SetValue(modal, true);
        modalType.GetProperty("ActiveSection")!.SetValue(
            modal, Enum.Parse(SettingsModalContract.SectionType, "Translation"));
        modalType.GetProperty("ChildContent")!.SetValue(modal, new RenderFragment(builder =>
        {
            builder.OpenElement(0, "div");
            builder.AddAttribute(1, "data-settings-state-owner", "panel");
            builder.AddContent(2, "settings panel");
            builder.CloseElement();
        }));

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(modal);

        Assert.Equal(5, SettingsModalContract.FindElements(frames,
            attributes => Equals(attributes.GetValueOrDefault("role"), "tab")).Count);
        Assert.Single(SettingsModalContract.FindElements(frames,
            attributes => attributes.ContainsKey("data-settings-state-owner")));
    }
}

internal static class SettingsModalContract
{
    internal static Type SectionType => RequireUiType("ReTran_App.Core.SettingsSection");

    internal static Type RequireUiType(string fullName)
    {
        Type? type = Type.GetType($"{fullName}, ReTran.UI", throwOnError: false);
        Assert.NotNull(type);
        return type!;
    }

    internal static object ParseSection(string? query)
    {
        MethodInfo? parse = RequireUiType("ReTran_App.Core.SettingsNavigation")
            .GetMethod("Parse", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(parse);
        return parse!.Invoke(null, [query])!;
    }

    internal static string ToQueryValue(object section)
    {
        MethodInfo? toQuery = RequireUiType("ReTran_App.Core.SettingsNavigation")
            .GetMethod("ToQueryValue", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(toQuery);
        return Assert.IsType<string>(toQuery!.Invoke(null, [section]));
    }

    internal static IComponent CreateComponent(Type type)
    {
        var component = Assert.IsAssignableFrom<IComponent>(Activator.CreateInstance(type));
        TrySetInjected(component, new I18nService());
        TrySetInjected(component, new JsInteropService());
        TrySetInjected(component, (IJSRuntime)new NoopJsRuntime());
        return component;
    }

    internal static void TrySetInjected<T>(IComponent component, T value) where T : class
    {
        PropertyInfo? property = component.GetType()
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .SingleOrDefault(candidate => candidate.PropertyType == typeof(T) &&
                candidate.GetCustomAttribute<InjectAttribute>() is not null);
        property?.SetValue(component, value);
    }

    internal static void SetInjected<T>(IComponent component, T value) where T : class
    {
        PropertyInfo property = component.GetType()
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(candidate => candidate.PropertyType == typeof(T) &&
                candidate.GetCustomAttribute<InjectAttribute>() is not null);
        property.SetValue(component, value);
    }

    internal static RenderTreeFrame[] RenderFrames(IComponent component)
    {
        MethodInfo? buildRenderTree = component.GetType().GetMethod(
            "BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(buildRenderTree);
        var builder = new RenderTreeBuilder();
        buildRenderTree!.Invoke(component, [builder]);
        ArrayRange<RenderTreeFrame> range = builder.GetFrames();
        return range.Array.Take(range.Count).ToArray();
    }

    internal static SettingsElementFrame FindElement(
        RenderTreeFrame[] frames,
        Func<IReadOnlyDictionary<string, object?>, bool> predicate) =>
        Assert.Single(FindElements(frames, predicate));

    internal static IReadOnlyList<SettingsElementFrame> FindElements(
        RenderTreeFrame[] frames,
        Func<IReadOnlyDictionary<string, object?>, bool> predicate)
    {
        var matches = new List<SettingsElementFrame>();
        for (var index = 0; index < frames.Length; index++)
        {
            if (frames[index].FrameType != RenderTreeFrameType.Element) continue;
            Dictionary<string, object?> attributes = ReadAttributes(frames, ref index);
            if (predicate(attributes)) matches.Add(new SettingsElementFrame(attributes));
        }
        return matches;
    }

    internal static SettingsComponentFrame FindComponent(
        RenderTreeFrame[] frames,
        string fullName)
    {
        for (var index = 0; index < frames.Length; index++)
        {
            if (frames[index].FrameType != RenderTreeFrameType.Component) continue;
            if (frames[index].ComponentType.FullName != fullName) continue;
            Dictionary<string, object?> attributes = ReadAttributes(frames, ref index);
            return new SettingsComponentFrame(frames[index].ComponentType, attributes);
        }
        Assert.Fail($"Expected component {fullName} in the rendered tree.");
        throw new InvalidOperationException();
    }

    internal static bool HasClass(IReadOnlyDictionary<string, object?> attributes, string className) =>
        (attributes.GetValueOrDefault("class")?.ToString() ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains(className, StringComparer.Ordinal);

    internal static async Task InvokeHandlerAsync(object? handler, object? argument)
    {
        Assert.NotNull(handler);
        Delegate? callback = handler as Delegate;
        if (callback is null)
        {
            Type handlerType = handler!.GetType();
            callback = handlerType
                .GetProperty("Delegate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(handler) as Delegate
                ?? handlerType.GetField("Delegate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.GetValue(handler) as Delegate;
        }

        if (callback is not null)
        {
            ParameterInfo[] parameters = callback.Method.GetParameters();
            object? result = parameters.Length == 0
                ? callback.DynamicInvoke()
                : callback.DynamicInvoke(argument);
            await AwaitResult(result);
            return;
        }

        MethodInfo[] invocations = handler!.GetType().GetMethods()
            .Where(method => method.Name == "InvokeAsync" && method.GetParameters().Length <= 1)
            .ToArray();
        MethodInfo? invoke = invocations.SingleOrDefault(method =>
            method.GetParameters().Length == 1 && argument is not null &&
            method.GetParameters()[0].ParameterType.IsInstanceOfType(argument))
            ?? invocations.SingleOrDefault(method => method.GetParameters().Length == 0);
        Assert.NotNull(invoke);
        object? invocation = invoke!.GetParameters().Length == 0
            ? invoke.Invoke(handler, null)
            : invoke.Invoke(handler, [argument]);
        await AwaitResult(invocation);
    }

    internal static object CreateEventCallback(
        Type callbackType,
        Type valueType,
        Action<object?> callback)
    {
        var target = new GenericCallbackTarget(callback);
        MethodInfo invoke = typeof(GenericCallbackTarget).GetMethod("Invoke")!
            .MakeGenericMethod(valueType);
        Delegate strongDelegate = Delegate.CreateDelegate(
            typeof(Action<>).MakeGenericType(valueType), target, invoke);
        MethodInfo factory = typeof(EventCallbackFactory).GetMethods()
            .Single(method => method.Name == "Create" && method.IsGenericMethodDefinition &&
                method.GetParameters().Length == 2 &&
                method.GetParameters()[1].ParameterType.IsGenericType &&
                method.GetParameters()[1].ParameterType.GetGenericTypeDefinition() == typeof(Action<>))
            .MakeGenericMethod(valueType);
        object factoryInstance = typeof(EventCallback)
            .GetField("Factory", BindingFlags.Public | BindingFlags.Static)!
            .GetValue(null)!;
        object eventCallback = factory.Invoke(factoryInstance, [target, strongDelegate])!;
        Assert.Equal(callbackType, eventCallback.GetType());
        return eventCallback;
    }

    internal static void InvokePrivate(object target, string methodName, params object?[] arguments)
    {
        MethodInfo? method = target.GetType()
            .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .SingleOrDefault(candidate => candidate.Name == methodName &&
                candidate.GetParameters().Length == arguments.Length);
        Assert.NotNull(method);
        try
        {
            method!.Invoke(target, arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
        }
    }

    internal static T GetPrivateField<T>(object target, string name)
    {
        FieldInfo? field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return (T)field!.GetValue(target)!;
    }

    private static Dictionary<string, object?> ReadAttributes(RenderTreeFrame[] frames, ref int index)
    {
        var attributes = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (int attributeIndex = index + 1;
             attributeIndex < frames.Length && frames[attributeIndex].FrameType == RenderTreeFrameType.Attribute;
             attributeIndex++)
        {
            attributes[frames[attributeIndex].AttributeName] = frames[attributeIndex].AttributeValue;
            index = attributeIndex;
        }
        return attributes;
    }

    private static async Task AwaitResult(object? result)
    {
        if (result is Task task) await task;
        else if (result is ValueTask valueTask) await valueTask;
    }

    private sealed class GenericCallbackTarget(Action<object?> callback)
    {
        public void Invoke<T>(T value) => callback(value);
    }

    private sealed class NoopJsRuntime : IJSRuntime
    {
        private readonly NoopJsModule _module = new();

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier == "import") return ValueTask.FromResult((TValue)(object)_module);
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args) => InvokeAsync<TValue>(identifier, args);
    }

    private sealed class NoopJsModule : IJSObjectReference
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

internal sealed record SettingsElementFrame(IReadOnlyDictionary<string, object?> Attributes);

internal sealed record SettingsComponentFrame(
    Type ComponentType,
    IReadOnlyDictionary<string, object?> Attributes);
#pragma warning restore BL0006
