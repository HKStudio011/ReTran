using ReTran_App.Services;

public class AppearanceRulesTests
{
    private const string AssetId = "0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("transparent", "fit")]
    [InlineData("frosted", "stretch")]
    public void SanitizeAppearance_ValidEnumsAndGuidN_ArePreserved(string glass, string fit)
    {
        var current = AppSettings.Default with
        {
            AppearanceGlass = glass,
            AppearanceGlassStrength = 100,
            WallpaperAssetId = AssetId,
            WallpaperFit = fit,
            WallpaperOpacity = 100,
            WallpaperBlur = 24,
            WallpaperFade = false,
            AppearanceRevision = 12,
        };

        AppSettings sanitized = AppearanceRules.SanitizeAppearance(current);

        Assert.Equal(glass, sanitized.AppearanceGlass);
        Assert.Equal(100, sanitized.AppearanceGlassStrength);
        Assert.Equal(AssetId, sanitized.WallpaperAssetId);
        Assert.Equal(fit, sanitized.WallpaperFit);
        Assert.Equal(100, sanitized.WallpaperOpacity);
        Assert.Equal(24, sanitized.WallpaperBlur);
        Assert.False(sanitized.WallpaperFade);
        Assert.Equal(12, sanitized.AppearanceRevision);
    }

    [Theory]
    [InlineData("opaque", "cover")]
    [InlineData("OFF", "FIT")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void SanitizeAppearance_InvalidEnums_UseCompatibilityFallbacks(
        string? glass, string? fit)
    {
        var current = AppSettings.Default with
        {
            AppearanceGlass = glass!,
            WallpaperFit = fit!,
            AppearanceRevision = 6,
        };

        AppSettings sanitized = AppearanceRules.SanitizeAppearance(current);

        Assert.Equal("off", sanitized.AppearanceGlass);
        Assert.Equal("fill", sanitized.WallpaperFit);
        Assert.Equal(6, sanitized.AppearanceRevision);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("../0123456789abcdef0123456789abcdef")]
    [InlineData("not-a-guid")]
    public void SanitizeAppearance_InvalidAssetIds_ClearWallpaper(string? assetId)
    {
        var current = AppSettings.Default with
        {
            WallpaperAssetId = assetId,
            AppearanceRevision = 3,
        };

        AppSettings sanitized = AppearanceRules.SanitizeAppearance(current);

        Assert.Null(sanitized.WallpaperAssetId);
        Assert.Equal(3, sanitized.AppearanceRevision);
    }

    [Theory]
    [InlineData(-1, -1, -1, -7, 0, 0, 0, 0)]
    [InlineData(101, 101, 25, 9, 100, 100, 24, 9)]
    [InlineData(0, 0, 0, 0, 0, 0, 0, 0)]
    [InlineData(100, 100, 24, int.MaxValue, 100, 100, 24, int.MaxValue)]
    public void SanitizeAppearance_ClampsRangesAndOnlyRepairsNegativeRevision(
        int strength,
        int opacity,
        int blur,
        int revision,
        int expectedStrength,
        int expectedOpacity,
        int expectedBlur,
        int expectedRevision)
    {
        var current = AppSettings.Default with
        {
            AppearanceGlassStrength = strength,
            WallpaperOpacity = opacity,
            WallpaperBlur = blur,
            AppearanceRevision = revision,
        };

        AppSettings sanitized = AppearanceRules.SanitizeAppearance(current);

        Assert.Equal(expectedStrength, sanitized.AppearanceGlassStrength);
        Assert.Equal(expectedOpacity, sanitized.WallpaperOpacity);
        Assert.Equal(expectedBlur, sanitized.WallpaperBlur);
        Assert.Equal(expectedRevision, sanitized.AppearanceRevision);
    }

    [Fact]
    public void SanitizeAppearance_OffWithWallpaper_KeepsIndependentBlendSettingsAndUnrelatedFields()
    {
        var current = AppSettings.Default with
        {
            Dst = "ja",
            OcrDet = "keep-this-det",
            OverlayCornerTicks = false,
            AppearanceGlass = "off",
            AppearanceGlassStrength = 0,
            WallpaperAssetId = AssetId,
            WallpaperFit = "fill",
            WallpaperOpacity = 37,
            WallpaperBlur = 5,
            WallpaperFade = false,
            AppearanceRevision = 8,
        };

        AppSettings sanitized = AppearanceRules.SanitizeAppearance(current);

        // Off disables glass only; wallpaper still blends over the solid base by opacity.
        Assert.Equal("off", sanitized.AppearanceGlass);
        Assert.Equal(AssetId, sanitized.WallpaperAssetId);
        Assert.Equal(37, sanitized.WallpaperOpacity);
        Assert.Equal(5, sanitized.WallpaperBlur);
        Assert.False(sanitized.WallpaperFade);
        Assert.Equal(8, sanitized.AppearanceRevision);
        Assert.Equal("ja", sanitized.Dst);
        Assert.Equal("keep-this-det", sanitized.OcrDet);
        Assert.False(sanitized.OverlayCornerTicks);
    }

    [Fact]
    public void IsAppearanceEqual_IgnoresRevisionAndUnrelatedFields()
    {
        var left = AppSettings.Default with
        {
            AppearanceGlass = "frosted",
            AppearanceGlassStrength = 66,
            WallpaperAssetId = AssetId,
            WallpaperFit = "fit",
            WallpaperOpacity = 44,
            WallpaperBlur = 10,
            WallpaperFade = false,
            AppearanceRevision = 2,
        };
        var right = left with
        {
            Provider = "deepl",
            Dst = "en",
            OcrFps = 9,
            OverlayCornerTicks = false,
            AppearanceRevision = 99,
        };

        Assert.True(AppearanceRules.IsAppearanceEqual(left, right));
    }

    [Fact]
    public void IsAppearanceEqual_DetectsEveryAppearanceFieldChange()
    {
        var current = AppSettings.Default with
        {
            AppearanceGlass = "frosted",
            AppearanceGlassStrength = 66,
            WallpaperAssetId = AssetId,
            WallpaperFit = "fit",
            WallpaperOpacity = 44,
            WallpaperBlur = 10,
            WallpaperFade = false,
            AppearanceRevision = 2,
        };

        Assert.False(AppearanceRules.IsAppearanceEqual(
            current, current with { AppearanceGlass = "transparent" }));
        Assert.False(AppearanceRules.IsAppearanceEqual(
            current, current with { AppearanceGlassStrength = 65 }));
        Assert.False(AppearanceRules.IsAppearanceEqual(
            current, current with { WallpaperAssetId = "fedcba9876543210fedcba9876543210" }));
        Assert.False(AppearanceRules.IsAppearanceEqual(
            current, current with { WallpaperFit = "stretch" }));
        Assert.False(AppearanceRules.IsAppearanceEqual(
            current, current with { WallpaperOpacity = 45 }));
        Assert.False(AppearanceRules.IsAppearanceEqual(
            current, current with { WallpaperBlur = 11 }));
        Assert.False(AppearanceRules.IsAppearanceEqual(
            current, current with { WallpaperFade = true }));
    }

    [Fact]
    public void ApplyAppearance_NoOpAfterSanitizingAtMaximumRevision_DoesNotChangeOrOverflow()
    {
        var current = AppSettings.Default with
        {
            AppearanceGlass = "off",
            AppearanceGlassStrength = 100,
            WallpaperAssetId = null,
            WallpaperFit = "fill",
            WallpaperOpacity = 100,
            WallpaperBlur = 24,
            WallpaperFade = true,
            AppearanceRevision = int.MaxValue,
        };
        var update = new AppearancePreferenceUpdate(
            "invalid", 101, "not-a-guid", "cover", 101, 25, true);

        AppSettings applied = AppearanceRules.ApplyAppearance(current, update);

        Assert.Equal(current, applied);
        Assert.Equal(int.MaxValue, applied.AppearanceRevision);
    }

    [Fact]
    public void ApplyAppearance_RealChange_SanitizesOnlyAppearanceAndIncrementsRevision()
    {
        var current = AppSettings.Default with
        {
            Provider = "deepl",
            Dst = "ja",
            OcrDet = "keep-this-det",
            OverlayCornerTicks = false,
            AppearanceRevision = 4,
        };
        var update = new AppearancePreferenceUpdate(
            "frosted", 120, AssetId, "cover", -3, 99, false);

        AppSettings applied = AppearanceRules.ApplyAppearance(current, update);

        Assert.Equal("frosted", applied.AppearanceGlass);
        Assert.Equal(100, applied.AppearanceGlassStrength);
        Assert.Equal(AssetId, applied.WallpaperAssetId);
        Assert.Equal("fill", applied.WallpaperFit);
        Assert.Equal(0, applied.WallpaperOpacity);
        Assert.Equal(24, applied.WallpaperBlur);
        Assert.False(applied.WallpaperFade);
        Assert.Equal(5, applied.AppearanceRevision);
        Assert.Equal("deepl", applied.Provider);
        Assert.Equal("ja", applied.Dst);
        Assert.Equal("keep-this-det", applied.OcrDet);
        Assert.False(applied.OverlayCornerTicks);
    }

    [Fact]
    public void NeedsWallpaperReload_OnlyAssetOrPreparedBlurChangesRequireANewStream()
    {
        var method = typeof(AppearanceRules).GetMethod(
            "NeedsWallpaperReload",
            System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        var current = AppSettings.Default with
        {
            WallpaperAssetId = AssetId,
            WallpaperFit = "fill",
            WallpaperOpacity = 25,
            WallpaperBlur = 8,
            WallpaperFade = true,
        };

        bool NeedsReload(AppSettings left, AppSettings right) =>
            (bool)method!.Invoke(null, [left, right])!;

        Assert.False(NeedsReload(current, current with
        {
            AppearanceGlass = "frosted",
            AppearanceGlassStrength = 90,
            WallpaperFit = "stretch",
            WallpaperOpacity = 70,
            WallpaperFade = false,
            AppearanceRevision = 99,
        }));
        Assert.True(NeedsReload(current, current with { WallpaperBlur = 9 }));
        Assert.True(NeedsReload(current, current with { WallpaperAssetId = null }));
        Assert.True(NeedsReload(current with { WallpaperAssetId = null }, current));
    }

    [Fact]
    public void ApplyAppearance_RevisionOverflow_ThrowsAndLeavesCurrentUntouched()
    {
        var current = AppSettings.Default with { AppearanceRevision = int.MaxValue };
        var update = new AppearancePreferenceUpdate(
            "transparent", 60, null, "fill", 25, 8, true);

        Assert.Throws<OverflowException>(() => AppearanceRules.ApplyAppearance(current, update));

        Assert.Equal(int.MaxValue, current.AppearanceRevision);
        Assert.Equal("off", current.AppearanceGlass);
    }
}
