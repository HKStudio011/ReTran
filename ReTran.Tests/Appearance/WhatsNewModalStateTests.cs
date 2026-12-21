using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using ReTran_App.Services;

namespace ReTran.Tests.Appearance;

public class WhatsNewModalStateTests
{
    private const string HeroAssetPath = "_content/ReTran.UI/whats-new/settings-appearance.svg";
    private const string KnownContentVersion = "0.4.0.0";
    private static readonly string CurrentVersion =
        typeof(ReTran_App.MauiProgram).Assembly.GetName().Version!.ToString();

    [Fact]
    public void Catalog_KnownVersion_ReturnsCompleteLocalizedContent()
    {
        WhatsNewContent? content = WhatsNewCatalog.Find(KnownContentVersion);

        Assert.NotNull(content);
        Assert.Equal(KnownContentVersion, content.Version);
        Assert.Equal(HeroAssetPath, content.HeroAssetPath);
        Assert.Equal(
            [
                "whatsNew.settingsAppearance.sections",
                "whatsNew.settingsAppearance.frosted",
                "whatsNew.settingsAppearance.synchronizedResults",
            ],
            content.Features.Select(feature => feature.TitleKey));
        Assert.All(content.Features, feature => Assert.False(string.IsNullOrWhiteSpace(feature.BodyKey)));

        AssertLocalized(content.TitleKey);
        Assert.All(content.Features, feature =>
        {
            AssertLocalized(feature.TitleKey);
            AssertLocalized(feature.BodyKey);
        });
        AssertLocalized("whatsNew.heroAlt");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-version")]
    [InlineData("0.3.0")]
    [InlineData("0.2.0.0")]
    public void Find_MissingInvalidOrNonExactCurrentVersion_ReturnsNoContent(string? version)
    {
        Assert.Null(WhatsNewCatalog.Find(version!));
    }

    [Fact]
    public void ShouldAutoShow_FreshInstallAfterSetup_IsEligible()
    {
        Assert.True(WhatsNewModalState.ShouldAutoShow(State(lastSeen: null), ValidContent()));
    }

    [Fact]
    public void ShouldAutoShow_UpgradeFromOlderVersion_IsEligible()
    {
        Assert.True(WhatsNewModalState.ShouldAutoShow(State(lastSeen: "0.2.0.0"), ValidContent()));
    }

    [Fact]
    public void ShouldAutoShow_CurrentVersionAlreadySeen_IsNotEligible()
    {
        Assert.False(WhatsNewModalState.ShouldAutoShow(State(lastSeen: CurrentVersion), ValidContent()));
    }

    [Fact]
    public void ShouldAutoShow_DowngradeFromNewerSeenVersion_IsNotEligible()
    {
        Assert.False(WhatsNewModalState.ShouldAutoShow(State(lastSeen: "999.0.0.0"), ValidContent()));
    }

    [Fact]
    public void ShouldAutoShow_SkippedReleases_EligibleOnlyForExactCurrentContent()
    {
        WhatsNewState state = State(lastSeen: "0.1.0.0");
        WhatsNewContent oldContent = ValidContent() with { Version = "0.2.0.0" };

        Assert.True(WhatsNewModalState.ShouldAutoShow(state, ValidContent()));
        Assert.False(WhatsNewModalState.ShouldAutoShow(state, oldContent));
    }

    [Fact]
    public void ShouldAutoShow_NoContentForCurrentVersion_IsNotEligible()
    {
        Assert.Null(WhatsNewCatalog.Find("0.2.0.0"));
        Assert.False(WhatsNewModalState.ShouldAutoShow(State(), content: null));
    }

    [Theory]
    [MemberData(nameof(InvalidContentCases))]
    public void ShouldAutoShow_InvalidContentMetadata_IsNotEligible(WhatsNewContent content)
    {
        Assert.False(WhatsNewModalState.ShouldAutoShow(State(), content));
    }

    [Theory]
    [InlineData("vi", "title", null)]
    [InlineData("vi", "title", "")]
    [InlineData("en", "title", "   ")]
    [InlineData("vi", "feature.title", null)]
    [InlineData("en", "feature.title", "")]
    [InlineData("vi", "feature.body", "")]
    [InlineData("en", "feature.body", null)]
    [InlineData("vi", "second.title", null)]
    [InlineData("en", "second.body", "   ")]
    public void ShouldAutoShow_MissingOrEmptyViEnText_IsNotEligible(
        string language,
        string key,
        string? replacement)
    {
        Dictionary<string, string> vi = LocalizationTable();
        Dictionary<string, string> en = LocalizationTable();
        Dictionary<string, string> table = language == "vi" ? vi : en;
        if (replacement is null)
        {
            table.Remove(key);
        }
        else
        {
            table[key] = replacement;
        }

        Assert.False(WhatsNewModalState.ShouldAutoShow(
            State(),
            LocalizationContent(),
            vi,
            en));
    }

    [Fact]
    public void ShouldAutoShow_CompleteLocalizationIncludingHeroAlt_IsEligible()
    {
        Assert.True(WhatsNewModalState.ShouldAutoShow(
            State(),
            LocalizationContent(),
            LocalizationTable(),
            LocalizationTable()));
    }

    [Theory]
    [InlineData("vi", null, true)]
    [InlineData("vi", null, false)]
    [InlineData("vi", "", false)]
    [InlineData("vi", "   ", false)]
    [InlineData("en", null, true)]
    [InlineData("en", null, false)]
    [InlineData("en", "", false)]
    [InlineData("en", "   ", false)]
    public void ShouldAutoShow_MissingNullEmptyOrWhitespaceHeroAlt_IsNotEligible(
        string language,
        string? replacement,
        bool missing)
    {
        Dictionary<string, string> vi = LocalizationTable();
        Dictionary<string, string> en = LocalizationTable();
        Dictionary<string, string> table = language == "vi" ? vi : en;
        if (missing)
        {
            table.Remove("whatsNew.heroAlt");
        }
        else
        {
            table["whatsNew.heroAlt"] = replacement!;
        }

        Assert.False(WhatsNewModalState.ShouldAutoShow(
            State(),
            LocalizationContent(),
            vi,
            en));
    }

    [Fact]
    public void ShouldAutoShow_SetupNotReady_IsBlocked()
    {
        Assert.False(WhatsNewModalState.ShouldAutoShow(
            State() with { SetupReady = false },
            ValidContent()));
    }

    [Fact]
    public void ShouldAutoShow_UpdateBusy_IsBlocked()
    {
        Assert.False(WhatsNewModalState.ShouldAutoShow(
            State() with { UpdateBusy = true },
            ValidContent()));
    }

    [Fact]
    public void ShouldAutoShow_LlmStartupVisible_IsBlocked()
    {
        Assert.False(WhatsNewModalState.ShouldAutoShow(
            State() with { LlmStartupVisible = true },
            ValidContent()));
    }

    [Fact]
    public void ShouldAutoShow_CaptureRunning_IsBlocked()
    {
        Assert.False(WhatsNewModalState.ShouldAutoShow(
            State() with { CaptureRunning = true },
            ValidContent()));
    }

    [Fact]
    public void ShouldAutoShow_OtherModalOpen_IsBlocked()
    {
        Assert.False(WhatsNewModalState.ShouldAutoShow(
            State() with { OtherModalOpen = true },
            ValidContent()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-version")]
    [InlineData("1.2.3.4.5")]
    public void ShouldAutoShow_InvalidCurrentVersion_IsNotEligibleWithoutThrowing(string? version)
    {
        WhatsNewContent content = ValidContent() with { Version = version! };

        Assert.False(WhatsNewModalState.ShouldAutoShow(
            State() with { CurrentVersion = version! },
            content));
    }

    [Fact]
    public void ShouldAutoShow_InvalidLastSeenVersion_IsTreatedAsUnseenWithoutMutation()
    {
        WhatsNewState state = State(lastSeen: "not-a-version");
        WhatsNewContent content = ValidContent();

        bool first = WhatsNewModalState.ShouldAutoShow(state, content);
        bool second = WhatsNewModalState.ShouldAutoShow(state, content);

        Assert.True(first);
        Assert.Equal(first, second);
        Assert.Equal("not-a-version", state.LastSeenVersion);
        Assert.Equal(CurrentVersion, content.Version);
    }

    [Fact]
    public void ManualPath_BypassesCaptureAndSeenVersionButNotModalStacking()
    {
        WhatsNewState manual = State(lastSeen: CurrentVersion) with
        {
            CaptureRunning = true,
            Manual = true,
        };

        Assert.True(WhatsNewModalState.ShouldAutoShow(manual, ValidContent()));
        Assert.False(WhatsNewModalState.ShouldAutoShow(
            manual with { OtherModalOpen = true },
            ValidContent()));
        Assert.False(WhatsNewModalState.ShouldAutoShow(
            manual with { Manual = false },
            ValidContent()));
    }

    [Fact]
    public void ManualPath_DoesNotBypassSetupUpdateOrLlmStartupGates()
    {
        WhatsNewState manual = State(lastSeen: CurrentVersion) with { Manual = true };

        Assert.False(WhatsNewModalState.ShouldAutoShow(
            manual with { SetupReady = false }, ValidContent()));
        Assert.False(WhatsNewModalState.ShouldAutoShow(
            manual with { UpdateBusy = true }, ValidContent()));
        Assert.False(WhatsNewModalState.ShouldAutoShow(
            manual with { LlmStartupVisible = true }, ValidContent()));
    }

    [Theory]
    [InlineData("vi", "Có gì mới trong ReTran 0.4.0.0", "Khám phá Appearance", "Để sau")]
    [InlineData("en", "What's new in ReTran 0.4.0.0", "Explore Appearance", "Later")]
    public void WhatsNewModal_LocalContent_HasLocalizedDialogHeroFeaturesAndActions(
        string language,
        string versionTitle,
        string exploreLabel,
        string laterLabel)
    {
        IComponent modal = CreateModal(language, open: true, WhatsNewCatalog.Find(KnownContentVersion));

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(modal);
        SettingsElementFrame dialog = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("role"), "dialog"));
        Assert.Equal("true", dialog.Attributes.GetValueOrDefault("aria-modal"));
        Assert.Equal("whats-new-title", dialog.Attributes.GetValueOrDefault("aria-labelledby"));
        Assert.Equal("-1", dialog.Attributes.GetValueOrDefault("tabindex")?.ToString());

        SettingsElementFrame hero = SettingsModalContract.FindElement(frames,
            attributes => attributes.ContainsKey("src"));
        Assert.Equal(HeroAssetPath, hero.Attributes.GetValueOrDefault("src"));
        var localization = new I18nService();
        localization.Set(language);
        Assert.Equal(localization["whatsNew.heroAlt"], hero.Attributes.GetValueOrDefault("alt"));

        Assert.Equal(3, SettingsModalContract.FindElements(frames,
            attributes => SettingsModalContract.HasClass(attributes, "rt-whats-new-feature")).Count);
        string text = string.Join('\n', frames
            .Where(frame => frame.FrameType == RenderTreeFrameType.Text)
            .Select(frame => frame.TextContent));
        Assert.Contains(versionTitle, text, StringComparison.Ordinal);
        Assert.Contains(exploreLabel, text, StringComparison.Ordinal);
        Assert.Contains(laterLabel, text, StringComparison.Ordinal);
        Assert.Contains(localization["whatsNew.settingsAppearance.title"],
            text, StringComparison.Ordinal);

        SettingsElementFrame explore = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-whats-new-action"), "explore"));
        Assert.True(SettingsModalContract.HasClass(explore.Attributes, "rt-btn-primary"));
        Assert.DoesNotContain(frames, frame => frame.FrameType == RenderTreeFrameType.Attribute &&
            (frame.AttributeName == "autoplay" || frame.AttributeName == "data-carousel"));
    }

    [Fact]
    public void WhatsNewModal_NullContent_RendersNoEmptyDialog()
    {
        IComponent modal = CreateModal("vi", open: true, content: null);

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(modal);

        Assert.Empty(SettingsModalContract.FindElements(frames,
            attributes => Equals(attributes.GetValueOrDefault("role"), "dialog")));
        Assert.DoesNotContain(frames, frame => frame.FrameType == RenderTreeFrameType.Element &&
            frame.ElementName == "img");
    }

    [Fact]
    public async Task WhatsNewModal_EscapeBackdropLaterAndExplore_InvokeTheirExplicitActions()
    {
        Type modalType = SettingsModalContract.RequireUiType("ReTran_App.Components.Shared.WhatsNewModal");
        IComponent modal = CreateModal("vi", open: true, ValidContent());
        var dismissed = 0;
        var explored = 0;
        modalType.GetProperty("Dismissed")!.SetValue(modal,
            EventCallback.Factory.Create(new object(), (Action)(() => dismissed++)));
        modalType.GetProperty("AppearanceRequested")!.SetValue(modal,
            EventCallback.Factory.Create(new object(), (Action)(() => explored++)));
        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(modal);

        SettingsElementFrame dialog = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("role"), "dialog"));
        await SettingsModalContract.InvokeHandlerAsync(
            dialog.Attributes["onkeydown"], new KeyboardEventArgs { Key = "Escape" });
        SettingsElementFrame backdrop = SettingsModalContract.FindElement(frames,
            attributes => SettingsModalContract.HasClass(attributes, "rt-whats-new-backdrop"));
        await SettingsModalContract.InvokeHandlerAsync(
            backdrop.Attributes["onclick"], new MouseEventArgs());
        SettingsElementFrame later = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-whats-new-action"), "later"));
        await SettingsModalContract.InvokeHandlerAsync(later.Attributes["onclick"], new MouseEventArgs());
        SettingsElementFrame explore = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-whats-new-action"), "explore"));
        await SettingsModalContract.InvokeHandlerAsync(explore.Attributes["onclick"], new MouseEventArgs());

        Assert.Equal(3, dismissed);
        Assert.Equal(1, explored);
    }

    [Fact]
    public async Task WhatsNewModal_FocusLifecycle_UsesOneOwnedTrapAndReleaseForRestore()
    {
        Type modalType = SettingsModalContract.RequireUiType("ReTran_App.Components.Shared.WhatsNewModal");
        IComponent modal = CreateModal("vi", open: true, ValidContent());
        var module = new RecordingFocusModule();
        var js = new JsInteropService();
        js.Initialize(new RecordingFocusRuntime(module));
        js.NotifyWebViewReady();
        SettingsModalContract.SetInjected(modal, js);

        await SettingsModalContract.InvokeMethodAsync(modal, "OnAfterRenderAsync", true);
        (string Name, object?[] Args) trap = Assert.Single(module.Calls, call => call.Name == "trapFocus");
        string ownerId = Assert.IsType<string>(trap.Args[1]);
        Assert.StartsWith("whats-new-modal-", ownerId, StringComparison.Ordinal);

        modalType.GetProperty("Open")!.SetValue(modal, false);
        await SettingsModalContract.InvokeMethodAsync(modal, "OnAfterRenderAsync", false);

        (string Name, object?[] Args) release = Assert.Single(
            module.Calls, call => call.Name == "releaseFocus");
        Assert.Equal(ownerId, release.Args[0]);
        await js.DisposeAsync();
    }

    private static IComponent CreateModal(string language, bool open, WhatsNewContent? content)
    {
        Type modalType = SettingsModalContract.RequireUiType("ReTran_App.Components.Shared.WhatsNewModal");
        IComponent modal = SettingsModalContract.CreateComponent(modalType);
        var localization = new I18nService();
        localization.Set(language);
        SettingsModalContract.SetInjected(modal, localization);
        modalType.GetProperty("Open")!.SetValue(modal, open);
        modalType.GetProperty("Content")!.SetValue(modal, content);
        return modal;
    }

    private sealed class RecordingFocusRuntime(IJSObjectReference module) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult((TValue)(object)module);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    private sealed class RecordingFocusModule : IJSObjectReference
    {
        public List<(string Name, object?[] Args)> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public static TheoryData<WhatsNewContent> InvalidContentCases()
    {
        WhatsNewContent valid = ValidContent();
        TheoryData<WhatsNewContent> cases = new()
        {
            valid with { Version = null! },
            valid with { Version = "" },
            valid with { Version = "invalid" },
            valid with { Version = "0.2.0.0" },
            valid with { TitleKey = null! },
            valid with { TitleKey = " " },
            valid with { TitleKey = "whatsNew.missing" },
            valid with { HeroAssetPath = null! },
            valid with { HeroAssetPath = "" },
            valid with { HeroAssetPath = "https://example.com/hero.svg" },
            valid with { HeroAssetPath = "_content/ReTran.UI/whats-new/../secret.svg" },
            valid with { HeroAssetPath = "_content/ReTran.UI/whats-new/hero.png" },
            valid with { Features = null! },
            valid with { Features = [] },
            valid with
            {
                Features =
                [
                    new("settings.nav.translation", "settings.appearance.glass"),
                    new("settings.nav.ocr", "settings.appearance.glass"),
                    new("settings.nav.overlay", "settings.appearance.glass"),
                    new("settings.nav.system", "settings.appearance.glass"),
                ],
            },
            valid with { Features = [null!] },
            valid with { Features = [new(null!, "settings.appearance.glass")] },
            valid with { Features = [new("settings.nav.appearance", "")] },
            valid with { Features = [new("settings.nav.appearance", "whatsNew.missing")] },
        };
        return cases;
    }

    private static WhatsNewState State(string? lastSeen = null) => new(
        CurrentVersion,
        lastSeen,
        SetupReady: true,
        UpdateBusy: false,
        LlmStartupVisible: false,
        CaptureRunning: false,
        OtherModalOpen: false);

    private static WhatsNewContent ValidContent() => new(
        CurrentVersion,
        "settings.nav.system",
        HeroAssetPath,
        [new WhatsNewFeature("settings.nav.appearance", "settings.appearance.glass")]);

    private static WhatsNewContent LocalizationContent() => new(
        CurrentVersion,
        "title",
        HeroAssetPath,
        [
            new WhatsNewFeature("feature.title", "feature.body"),
            new WhatsNewFeature("second.title", "second.body"),
        ]);

    private static Dictionary<string, string> LocalizationTable() => new()
    {
        ["whatsNew.heroAlt"] = "Hero illustration",
        ["title"] = "Title",
        ["feature.title"] = "Feature",
        ["feature.body"] = "Feature body",
        ["second.title"] = "Second feature",
        ["second.body"] = "Second feature body",
    };

    private static void AssertLocalized(string key)
    {
        Assert.True(I18nStrings.Vi.TryGetValue(key, out string? vi), $"Missing vi key: {key}");
        Assert.True(I18nStrings.En.TryGetValue(key, out string? en), $"Missing en key: {key}");
        Assert.False(string.IsNullOrWhiteSpace(vi), $"Empty vi value: {key}");
        Assert.False(string.IsNullOrWhiteSpace(en), $"Empty en value: {key}");
    }
}
