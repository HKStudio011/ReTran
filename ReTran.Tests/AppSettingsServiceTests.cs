using System.Text.Json;
using ReTran_App.Services;

public class AppSettingsServiceTests : IDisposable
{
    private readonly string _dir;
    private readonly string _path;

    public AppSettingsServiceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"retran-settings-{Guid.NewGuid():N}");
        _path = Path.Combine(_dir, "settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void MissingFile_ReturnsDefaults()
    {
        var service = new AppSettingsService(_path);
        Assert.False(File.Exists(_path));

        AppSettings settings = service.Load();

        Assert.Equal(AppSettings.Default, settings);
        Assert.Equal("google", settings.Provider);
        Assert.Equal("auto", settings.Src);
        Assert.Equal("vi", settings.Dst);
        Assert.Null(settings.ApiKey);
        Assert.Equal("PP-OCRv6_small_det", settings.OcrDet);
        Assert.Equal("PP-OCRv6_small_rec", settings.OcrRec);
        Assert.Null(settings.OcrEngine);
        Assert.Equal(3, settings.OcrFps);
        Assert.Equal(10, settings.CaptureFps);
    }

    [Fact]
    public void OverlayCornerTicks_DefaultAndOldPositionalCall_DefaultTrue()
    {
        var positional = new AppSettings("deepl", "en", "ja", "secret-key");

        Assert.True(AppSettings.Default.OverlayCornerTicks);
        Assert.True(positional.OverlayCornerTicks);
    }

    [Fact]
    public void ResultGameStyle_DefaultAndOldPositionalCall_DefaultFalse()
    {
        var positional = new AppSettings("deepl", "en", "ja", "secret-key");

        Assert.False(AppSettings.Default.ResultGameStyle);
        Assert.False(positional.ResultGameStyle);
    }

    [Fact]
    public void ResultGameStyle_SaveThenLoad_RoundTripsTrue()
    {
        var service = new AppSettingsService(_path);
        var saved = AppSettings.Default with { ResultGameStyle = true };

        service.Save(saved);
        AppSettings loaded = service.Load();

        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(_path));
        Assert.True(json.RootElement.GetProperty("resultGameStyle").GetBoolean());
        Assert.True(loaded.ResultGameStyle);
        Assert.Equal(saved, loaded);
    }

    [Fact]
    public void LegacyFile_WithoutResultGameStyle_DefaultsFalse()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_path, """{"provider":"google","src":"auto","dst":"vi"}""");
        var service = new AppSettingsService(_path);

        AppSettings settings = service.Load();

        Assert.False(settings.ResultGameStyle);
    }

    [Fact]
    public void AppearanceDefaults_OldPositionalCall_MatchesCompatibilityDefault()
    {
        var positional = new AppSettings("deepl", "en", "ja", "secret-key");

        Assert.Equal("off", AppSettings.Default.AppearanceGlass);
        Assert.Equal(60, AppSettings.Default.AppearanceGlassStrength);
        Assert.Null(AppSettings.Default.WallpaperAssetId);
        Assert.Equal("fill", AppSettings.Default.WallpaperFit);
        Assert.Equal(25, AppSettings.Default.WallpaperOpacity);
        Assert.Equal(8, AppSettings.Default.WallpaperBlur);
        Assert.True(AppSettings.Default.WallpaperFade);
        Assert.Equal(0, AppSettings.Default.AppearanceRevision);

        Assert.Equal("off", positional.AppearanceGlass);
        Assert.Equal(60, positional.AppearanceGlassStrength);
        Assert.Null(positional.WallpaperAssetId);
        Assert.Equal("fill", positional.WallpaperFit);
        Assert.Equal(25, positional.WallpaperOpacity);
        Assert.Equal(8, positional.WallpaperBlur);
        Assert.True(positional.WallpaperFade);
        Assert.Equal(0, positional.AppearanceRevision);
    }

    [Fact]
    public void LegacyFile_WithoutAppearanceFields_LoadsDefaultsWithoutRewrite()
    {
        Directory.CreateDirectory(_dir);
        byte[] original = """{"provider":"google","src":"auto","dst":"vi"}"""u8.ToArray();
        File.WriteAllBytes(_path, original);
        var service = new AppSettingsService(_path);

        AppSettings settings = service.Load();

        Assert.Equal("off", settings.AppearanceGlass);
        Assert.Equal(60, settings.AppearanceGlassStrength);
        Assert.Null(settings.WallpaperAssetId);
        Assert.Equal("fill", settings.WallpaperFit);
        Assert.Equal(25, settings.WallpaperOpacity);
        Assert.Equal(8, settings.WallpaperBlur);
        Assert.True(settings.WallpaperFade);
        Assert.Equal(0, settings.AppearanceRevision);
        Assert.Equal(original, File.ReadAllBytes(_path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void AppearanceFields_SaveThenLoad_RoundTrip()
    {
        var service = new AppSettingsService(_path);
        var saved = AppSettings.Default with
        {
            AppearanceGlass = "frosted",
            AppearanceGlassStrength = 73,
            WallpaperAssetId = "0123456789abcdef0123456789ABCDEF",
            WallpaperFit = "fit",
            WallpaperOpacity = 0,
            WallpaperBlur = 24,
            WallpaperFade = false,
            AppearanceRevision = 17,
        };

        service.Save(saved);
        AppSettings loaded = service.Load();

        Assert.Equal("frosted", loaded.AppearanceGlass);
        Assert.Equal(73, loaded.AppearanceGlassStrength);
        Assert.Equal("0123456789abcdef0123456789ABCDEF", loaded.WallpaperAssetId);
        Assert.Equal("fit", loaded.WallpaperFit);
        Assert.Equal(0, loaded.WallpaperOpacity);
        Assert.Equal(24, loaded.WallpaperBlur);
        Assert.False(loaded.WallpaperFade);
        Assert.Equal(17, loaded.AppearanceRevision);
        Assert.Equal(saved, loaded);
    }

    [Fact]
    public void UnrelatedWithUpdate_PreservesAppearanceFields()
    {
        var current = AppSettings.Default with
        {
            AppearanceGlass = "transparent",
            AppearanceGlassStrength = 41,
            WallpaperAssetId = "fedcba9876543210fedcba9876543210",
            WallpaperFit = "stretch",
            WallpaperOpacity = 62,
            WallpaperBlur = 13,
            WallpaperFade = false,
            AppearanceRevision = 9,
        };

        AppSettings updated = current with { Dst = "en", OcrFps = 7 };

        Assert.Equal("en", updated.Dst);
        Assert.Equal(7, updated.OcrFps);
        Assert.Equal("transparent", updated.AppearanceGlass);
        Assert.Equal(41, updated.AppearanceGlassStrength);
        Assert.Equal("fedcba9876543210fedcba9876543210", updated.WallpaperAssetId);
        Assert.Equal("stretch", updated.WallpaperFit);
        Assert.Equal(62, updated.WallpaperOpacity);
        Assert.Equal(13, updated.WallpaperBlur);
        Assert.False(updated.WallpaperFade);
        Assert.Equal(9, updated.AppearanceRevision);
    }

    [Fact]
    public void LoadAndSanitizeAppearance_InvalidPersistedValues_DoesNotRewriteFile()
    {
        Directory.CreateDirectory(_dir);
        byte[] original = """
            {"provider":"google","src":"auto","dst":"vi","appearanceGlass":"opaque","appearanceGlassStrength":120,"wallpaperAssetId":"../wallpaper","wallpaperFit":"cover","wallpaperOpacity":-1,"wallpaperBlur":99,"wallpaperFade":false,"appearanceRevision":-8}
            """u8.ToArray();
        File.WriteAllBytes(_path, original);
        var service = new AppSettingsService(_path);

        AppSettings loaded = service.Load();
        AppSettings sanitized = AppearanceRules.SanitizeAppearance(loaded);

        Assert.Equal("off", sanitized.AppearanceGlass);
        Assert.Equal(100, sanitized.AppearanceGlassStrength);
        Assert.Null(sanitized.WallpaperAssetId);
        Assert.Equal("fill", sanitized.WallpaperFit);
        Assert.Equal(0, sanitized.WallpaperOpacity);
        Assert.Equal(24, sanitized.WallpaperBlur);
        Assert.False(sanitized.WallpaperFade);
        Assert.Equal(0, sanitized.AppearanceRevision);
        Assert.Equal(original, File.ReadAllBytes(_path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Update_AppearanceRevisionOverflow_AbortsWithoutWrite()
    {
        var service = new AppSettingsService(_path);
        service.Save(AppSettings.Default with { AppearanceRevision = int.MaxValue });
        byte[] original = File.ReadAllBytes(_path);
        var update = new AppearancePreferenceUpdate(
            "frosted", 60, null, "fill", 25, 8, true);

        Assert.Throws<OverflowException>(() =>
            service.Update(current => AppearanceRules.ApplyAppearance(current, update)));

        Assert.Equal(original, File.ReadAllBytes(_path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Equal(int.MaxValue, service.Load().AppearanceRevision);
        Assert.Equal("off", service.Load().AppearanceGlass);
    }

    [Fact]
    public void SaveThenLoad_Roundtrips()
    {
        var service = new AppSettingsService(_path);
        var saved = new AppSettings("deepl", "en", "ja", "secret-key");

        service.Save(saved);

        Assert.True(File.Exists(_path));
        Assert.Equal(saved, service.Load());

        service.Save(AppSettings.Default);
        Assert.Equal(AppSettings.Default, service.Load());
    }

    [Fact]
    public void LegacyFile_WithoutOverlayFields_LoadsOverlayDefaults()
    {
        Directory.CreateDirectory(_dir); // Save() would create it; a hand-written file needs the dir first.
        File.WriteAllText(_path, """{"provider":"google","src":"auto","dst":"vi"}""");
        var service = new AppSettingsService(_path);

        AppSettings settings = service.Load();

        Assert.Equal("google", settings.Provider);
        Assert.False(settings.OverlayOnGame);
        // File cũ không có cặp model OCR → nhận cặp mặc định small.
        Assert.Equal("PP-OCRv6_small_det", settings.OcrDet);
        Assert.Equal("PP-OCRv6_small_rec", settings.OcrRec);
    }

    [Fact]
    public void LegacyFile_WithoutOverlayCornerTicks_DefaultsTrue()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_path, """{"provider":"google","src":"auto","dst":"vi"}""");
        var service = new AppSettingsService(_path);

        AppSettings settings = service.Load();

        Assert.True(settings.OverlayCornerTicks);
    }

    [Fact]
    public void LegacyFile_WithRemovedPanelAndFontKeys_StillLoads()
    {
        // File do bản cũ ghi có overlayMode/overlayCorner/overlayFontScale (đã bỏ) — khóa lạ
        // bị bỏ qua, file cũ vẫn đọc được.
        Directory.CreateDirectory(_dir); // Save() would create it; a hand-written file needs the dir first.
        File.WriteAllText(_path, """{"provider":"google","src":"auto","dst":"vi","overlayMode":"panel","overlayCorner":"tr","overlayFontScale":1.25}""");
        var service = new AppSettingsService(_path);

        AppSettings settings = service.Load();

        Assert.Equal("google", settings.Provider);
        Assert.Equal("vi", settings.Dst);
    }

    [Fact]
    public void SaveThenLoad_Roundtrips_WithOcrPair()
    {
        var service = new AppSettingsService(_path);
        var saved = new AppSettings("google", "auto", "vi", null,
            OcrDet: "PP-OCRv6_tiny_det", OcrRec: "PP-OCRv6_tiny_rec");

        service.Save(saved);

        Assert.True(File.Exists(_path));
        Assert.Equal(saved, service.Load());
    }

    [Fact]
    public void SaveThenLoad_Roundtrips_WithOverlayFields()
    {
        var service = new AppSettingsService(_path);
        var saved = new AppSettings("google", "auto", "vi", null,
            OverlayOnGame: true);

        service.Save(saved);

        Assert.Equal(saved, service.Load());
    }

    [Fact]
    public void OverlayCornerTicks_SaveThenLoad_RoundTripsFalse()
    {
        var service = new AppSettingsService(_path);
        var saved = AppSettings.Default with { OverlayCornerTicks = false };

        service.Save(saved);
        AppSettings loaded = service.Load();

        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(_path));
        Assert.False(json.RootElement.GetProperty("overlayCornerTicks").GetBoolean());
        Assert.False(loaded.OverlayCornerTicks);
        Assert.Equal(saved, loaded);
    }

    [Fact]
    public void OcrEngine_RoundTrips_AndUnknownKeysSurviveLoad()
    {
        string path = Path.Combine(Path.GetTempPath(), $"retran-settings-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                {"provider":"google","src":"auto","dst":"vi",
                 "ocrEngine":{"text_det_thresh":0.35,"bogus":{"x":1}},"ocrFps":5,"captureFps":12}
                """);
            var svc = new AppSettingsService(path);
            AppSettings loaded = svc.Load();
            Assert.Equal(0.35, loaded.OcrEngine!["text_det_thresh"]!.GetValue<double>());
            Assert.NotNull(loaded.OcrEngine!["bogus"]);   // App giữ nguyên; Core lọc khi start
            Assert.Equal(5, loaded.OcrFps);
            Assert.Equal(12, loaded.CaptureFps);
            svc.Save(loaded);
            AppSettings again = svc.Load();
            Assert.Equal(0.35, again.OcrEngine!["text_det_thresh"]!.GetValue<double>());
            Assert.NotNull(again.OcrEngine!["bogus"]);    // key lạ cũng sống qua được save/load
            Assert.Equal(5, again.OcrFps);
            Assert.Equal(12, again.CaptureFps);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void OcrEngine_Absent_MeansDefaults()
    {
        // File cũ không có ocrEngine/ocrFps/captureFps -> null / 3 / 10.
        Directory.CreateDirectory(_dir); // Save() would create it; a hand-written file needs the dir first.
        File.WriteAllText(_path, """{"provider":"google","src":"auto","dst":"vi"}""");
        var service = new AppSettingsService(_path);

        AppSettings settings = service.Load();

        Assert.Null(settings.OcrEngine);
        Assert.Equal(3, settings.OcrFps);
        Assert.Equal(10, settings.CaptureFps);
    }

    [Fact]
    public void OcrMergeLines_RoundTrips()
    {
        var service = new AppSettingsService(_path);
        var off = AppSettings.Default with { OcrMergeLines = false };

        service.Save(off);
        Assert.False(service.Load().OcrMergeLines);

        service.Save(AppSettings.Default); // default is true
        Assert.True(service.Load().OcrMergeLines);
    }

    [Fact]
    public void OcrMergeLines_Absent_DefaultsTrue()
    {
        // File cũ không có ocrMergeLines -> mặc định true.
        Directory.CreateDirectory(_dir); // Save() would create it; a hand-written file needs the dir first.
        File.WriteAllText(_path, """{"provider":"google","src":"auto","dst":"vi"}""");
        var service = new AppSettingsService(_path);

        AppSettings settings = service.Load();

        Assert.True(settings.OcrMergeLines);
    }

    [Fact]
    public void MenuAndSourceParams_RoundTrip()
    {
        var service = new AppSettingsService(_path);
        var custom = AppSettings.Default with
        {
            FloatingMenuOn = false,
            FloatingMenuCollapsed = true,
            FloatingMenuX = 123,
            FloatingMenuY = 456,
            SourceUseWindow = true,
            SourceMonitor = 1,
            SourceHwnd = "0x1A2B3C",
        };

        service.Save(custom);
        AppSettings loaded = service.Load();

        Assert.False(loaded.FloatingMenuOn);
        Assert.True(loaded.FloatingMenuCollapsed);
        Assert.Equal(123, loaded.FloatingMenuX);
        Assert.Equal(456, loaded.FloatingMenuY);
        Assert.True(loaded.SourceUseWindow);
        Assert.Equal(1, loaded.SourceMonitor);
        Assert.Equal("0x1A2B3C", loaded.SourceHwnd);
    }

    [Fact]
    public void MenuAndSourceParams_Absent_DefaultsSafe()
    {
        // File cũ không có 7 key mới → đúng default (menu bật, nguồn = monitor 0, hwnd null).
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_path, """{"provider":"google","src":"auto","dst":"vi"}""");
        var service = new AppSettingsService(_path);

        AppSettings settings = service.Load();

        Assert.True(settings.FloatingMenuOn);
        Assert.False(settings.FloatingMenuCollapsed);
        Assert.Null(settings.FloatingMenuX);
        Assert.Null(settings.FloatingMenuY);
        Assert.False(settings.SourceUseWindow);
        Assert.Equal(0, settings.SourceMonitor);
        Assert.Null(settings.SourceHwnd);
    }

    [Fact]
    public void MergeThresholdParams_RoundTrip()
    {
        var service = new AppSettingsService(_path);
        var custom = AppSettings.Default with
        {
            OcrMergeGap = 0.25,
            OcrMergeHeight = 2.0,
            OcrMergeOverlap = 0.0,
        };

        service.Save(custom);
        AppSettings loaded = service.Load();

        Assert.Equal(0.25, loaded.OcrMergeGap);
        Assert.Equal(2.0, loaded.OcrMergeHeight);
        // 0.0 là giá trị hợp lệ của overlap, không được bị thay bằng default 0.5.
        Assert.Equal(0.0, loaded.OcrMergeOverlap);
    }

    [Fact]
    public void MergeThresholdParams_Absent_DefaultsCurrent()
    {
        // File cũ không có ba key ngưỡng → đúng ngưỡng hiện tại của LineGrouper (0.6 / 1.35 / 0.5),
        // không phải 0 hay 1.
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_path, """{"provider":"google","src":"auto","dst":"vi"}""");
        var service = new AppSettingsService(_path);

        AppSettings loaded = service.Load();

        Assert.Equal(0.6, loaded.OcrMergeGap);
        Assert.Equal(1.35, loaded.OcrMergeHeight);
        Assert.Equal(0.5, loaded.OcrMergeOverlap);
    }

    [Fact]
    public void LlmParams_RoundTrip()
    {
        var service = new AppSettingsService(_path);
        var custom = AppSettings.Default with
        {
            Provider = "llm",
            LlmMode = "api",
            LlmBaseUrl = "http://localhost:1234/v1",
            LlmApiKey = "sk-test",
            LlmApiModel = "llama-3.3-70b",
            LlmActiveModel = "Hy-MT2-7B-Q4_K_M",
            LlmSystemPrompt = "You are a translator.",
            LlmUserPrompt = "Translate: {source_text}",
        };

        service.Save(custom);
        AppSettings loaded = service.Load();

        Assert.Equal("llm", loaded.Provider);
        Assert.Equal("api", loaded.LlmMode);
        Assert.Equal("http://localhost:1234/v1", loaded.LlmBaseUrl);
        Assert.Equal("sk-test", loaded.LlmApiKey);
        Assert.Equal("llama-3.3-70b", loaded.LlmApiModel);
        Assert.Equal("Hy-MT2-7B-Q4_K_M", loaded.LlmActiveModel);
        Assert.Equal("You are a translator.", loaded.LlmSystemPrompt);
        Assert.Equal("Translate: {source_text}", loaded.LlmUserPrompt);
    }

    [Fact]
    public void LlmParams_Absent_DefaultsLocal()
    {
        // File cũ không có 7 key LLM → mặc định local + model catalog mặc định; prompt null
        // (= mặc định Hy-MT2 cả hai phía).
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_path, """{"provider":"google","src":"auto","dst":"vi"}""");
        var service = new AppSettingsService(_path);

        AppSettings settings = service.Load();

        Assert.Equal("local", settings.LlmMode);
        Assert.Equal("", settings.LlmBaseUrl);
        Assert.Null(settings.LlmApiKey);
        Assert.Equal("Hy-MT2-1.8B", settings.LlmApiModel);
        Assert.Equal("Hy-MT2-1.8B-UD-Q4_K_XL", settings.LlmActiveModel);
        Assert.Null(settings.LlmSystemPrompt);
        Assert.Null(settings.LlmUserPrompt);
    }

    [Fact]
    public void Update_TrulyMissingFile_UsesDefaultsAndCreatesIt()
    {
        var service = new AppSettingsService(_path);

        AppSettings updated = service.Update(current => current with { Dst = "en" });

        Assert.Equal("en", updated.Dst);
        Assert.Equal("en", service.Load().Dst);
        Assert.True(File.Exists(_path));
    }

    [Fact]
    public void Update_MalformedExistingFile_AbortsWithoutWriteOrDataLoss()
    {
        Directory.CreateDirectory(_dir);
        byte[] original = """{"provider":"google","src":"auto","dst":"""u8.ToArray();
        File.WriteAllBytes(_path, original);
        var service = new AppSettingsService(_path);
        bool updaterCalled = false;

        Assert.Throws<System.Text.Json.JsonException>(() => service.Update(current =>
        {
            updaterCalled = true;
            return current with { Dst = "en" };
        }));

        Assert.False(updaterCalled);
        Assert.Equal(original, File.ReadAllBytes(_path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Equal(AppSettings.Default, service.Load()); // public compatibility fallback remains
    }

    [Theory]
    [InlineData("""{"provider":"google","src":"auto"}""")]
    [InlineData("""{"provider":"","src":"auto","dst":"vi"}""")]
    public void Update_IncompleteRequiredFields_AbortsWithoutWriteOrDataLoss(string json)
    {
        Directory.CreateDirectory(_dir);
        byte[] original = System.Text.Encoding.UTF8.GetBytes(json);
        File.WriteAllBytes(_path, original);
        var service = new AppSettingsService(_path);
        bool updaterCalled = false;

        Assert.Throws<InvalidOperationException>(() => service.Update(current =>
        {
            updaterCalled = true;
            return current with { OcrDet = "PP-OCRv6_medium_det" };
        }));

        Assert.False(updaterCalled);
        Assert.Equal(original, File.ReadAllBytes(_path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Update_ExistingFileReadIOException_DoesNotRunUpdaterOrReplaceBytes()
    {
        Directory.CreateDirectory(_dir);
        byte[] original = """{"provider":"google","src":"auto","dst":"vi","ocrDet":"keep-me"}"""u8.ToArray();
        File.WriteAllBytes(_path, original);
        var service = new AppSettingsService(_path);
        bool updaterCalled = false;
        Exception? error;
        using (new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            error = Record.Exception(() => service.Update(current =>
            {
                updaterCalled = true;
                return current with { OcrDet = "overwrite-me" };
            }));
        }

        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.False(updaterCalled);
        Assert.Equal(original, File.ReadAllBytes(_path));
    }

    [Theory]
    [InlineData("io")]
    [InlineData("unauthorized")]
    public void Update_InjectedExistingFileReadFailure_NeverRunsUpdaterOrWrites(string failure)
    {
        Directory.CreateDirectory(_dir);
        byte[] original = """{"provider":"google","src":"auto","dst":"vi","ocrDet":"keep-me"}"""u8.ToArray();
        File.WriteAllBytes(_path, original);
        var service = new AppSettingsService(
            _path,
            fileExists: _ => true,
            readText: _ => throw (failure == "io"
                ? new IOException("fixture read failure")
                : new UnauthorizedAccessException("fixture access denied")));
        bool updaterCalled = false;

        Exception error = failure == "io"
            ? Assert.Throws<IOException>(() => service.Update(Update))
            : Assert.Throws<UnauthorizedAccessException>(() => service.Update(Update));

        Assert.NotNull(error);
        Assert.False(updaterCalled);
        Assert.Equal(original, File.ReadAllBytes(_path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Equal(AppSettings.Default, service.Load());

        AppSettings Update(AppSettings current)
        {
            updaterCalled = true;
            return current with { OcrDet = "overwrite-me" };
        }
    }

    [Fact]
    public async Task Update_ConcurrentWriters_PreserveBothFields()
    {
        var ocrWriter = new AppSettingsService(_path);
        var languageWriter = new AppSettingsService(_path);
        ocrWriter.Save(AppSettings.Default);
        using var start = new ManualResetEventSlim(false);
        Task[] writers = Enumerable.Range(0, 24).SelectMany(_ => new[]
        {
            Task.Run(() =>
            {
                start.Wait();
                ocrWriter.Update(current => current with { OcrDet = "PP-OCRv6_medium_det" });
            }),
            Task.Run(() =>
            {
                start.Wait();
                languageWriter.Update(current => current with { Dst = "en" });
            }),
        }).ToArray();

        start.Set();
        await Task.WhenAll(writers);

        AppSettings settings = ocrWriter.Load();
        Assert.Equal("PP-OCRv6_medium_det", settings.OcrDet);
        Assert.Equal("en", settings.Dst);
    }

    [Fact]
    public void Update_NullUpdater_Throws()
    {
        var service = new AppSettingsService(_path);

        Assert.Throws<ArgumentNullException>(() => service.Update(null!));
    }
}
