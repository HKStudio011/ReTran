# UI Contracts: Appearance, Settings modal và What’s New

## `AppSettings` additions

Thêm các optional constructor parameters sau `OverlayCornerTicks` để giữ positional calls hiện có:

```csharp
string AppearanceGlass = "off",
int AppearanceGlassStrength = 60,
string? WallpaperAssetId = null,
string WallpaperFit = "fill",
int WallpaperOpacity = 25,
int WallpaperBlur = 8,
bool WallpaperFade = true,
int AppearanceRevision = 0,
string? LastSeenWhatsNewVersion = null
```

`AppSettings.Default` tiếp tục dùng defaults này. Constraints và field semantics: `data-model.md` → `AppearancePreference`.

## Appearance rules trong `ReTran.UI/Services/AppearanceRules.cs`

```csharp
public sealed record AppearancePreferenceUpdate(
    string Glass,
    int Strength,
    string? WallpaperAssetId,
    string Fit,
    int Opacity,
    int Blur,
    bool Fade);

public static class AppearanceRules
{
    public static AppSettings SanitizeAppearance(AppSettings settings);
    public static AppSettings ApplyAppearance(
        AppSettings current,
        AppearancePreferenceUpdate update);
    public static bool IsAppearanceEqual(AppSettings left, AppSettings right);
}
```

- `SanitizeAppearance` trả bản sanitized, không ghi đĩa và không thay revision. Revision âm →0; asset id không đúng GUID `N` → null để tránh arbitrary lookup.
- `IsAppearanceEqual` chỉ so sánh Glass/strength/asset id/fit/opacity/blur/fade; không so sánh `AppearanceRevision`, `LastSeenWhatsNewVersion` hoặc unrelated fields.
- `ApplyAppearance` sanitize update, giữ mọi unrelated fields; chỉ tăng `checked(current.AppearanceRevision + 1)` khi một Appearance field thực sự đổi.
- Revision overflow là update failure; không wrap để tránh cache collision.

## Wallpaper stream contract trong `ReTran.UI/Contracts/IWallpaperStore.cs`

```csharp
public sealed record WallpaperAssetInfo(
    string Id,
    int Width,
    int Height,
    long LengthBytes,
    string ContentType);

public interface IWallpaperStore
{
    Task<WallpaperAssetInfo> ImportAsync(
        Stream input,
        string fileName,
        CancellationToken cancellationToken);

    Task<Stream> OpenReadAsync(
        string assetId,
        int blur,
        CancellationToken cancellationToken);

    Task DeleteAsync(
        string assetId,
        CancellationToken cancellationToken);
}
```

- `ImportAsync` nhận PNG/JPEG ≤10 MB/4096×4096 và trả normalized PNG info ≤64 MiB; không chấp path destination từ UI. Mỗi prepared PNG cũng ≤64 MiB và store giữ tối đa hai prepared variants/asset.
- `OpenReadAsync` trả read-only stream của prepared variant. Caller owns/disposes returned stream. Missing/invalid id/blur → `FileNotFoundException`/`ArgumentException`; UI fallback không crash.
- `DeleteAsync` idempotent cho asset đã biết; không nhận arbitrary path.

App implementation `AppWallpaperStore` có thêm App-only API không nằm trong UI contract:

```csharp
internal Task<PreparedWallpaperAsset> PrepareAsync(
    string assetId,
    int blur,
    CancellationToken cancellationToken);

internal sealed record PreparedWallpaperAsset(
    string AssetId,
    int Width,
    int Height,
    int Blur,
    string Path);
```

`PreparedWallpaperAsset.Path` chỉ được dùng bởi `PipelineController`/App render/feed; không đưa vào UI DTO, `OverlayFrame` hay OBS.

## `SettingsSection` và modal parameters

```csharp
public enum SettingsSection
{
    Translation,
    Ocr,
    Overlay,
    Appearance,
    System,
}

public static class SettingsNavigation
{
    public static SettingsSection Parse(string? value);
    public static string ToQueryValue(SettingsSection section);
}
```

`SettingsModal`:

```csharp
[Parameter] public bool Open { get; set; }
[Parameter] public SettingsSection ActiveSection { get; set; }
[Parameter] public EventCallback<SettingsSection> ActiveSectionChanged { get; set; }
[Parameter] public EventCallback Closed { get; set; }
[Parameter] public RenderFragment? ChildContent { get; set; }
```

`SettingsPanel` vẫn state owner và nhận `ActiveSection`/`ActiveSectionChanged`; `@key` chỉ thay khi một lần mở mới cần reload persisted state, không thay khi đổi section.

## `IWhatsNewUi`

```csharp
public interface IWhatsNewUi
{
    string CurrentVersion { get; }
    string? LastSeenVersion { get; }
    void MarkCurrentSeen();
}
```

- App implementation dùng `IAppUpdateService.CurrentVersion` và `AppSettingsService.Update`.
- `MarkCurrentSeen` chỉ ghi full current version; exceptions persistence nổ ra để UI báo lỗi mà vẫn đóng dialog.
- Đăng ký interface forward tới một `AppWhatsNewUi` singleton dùng chung existing update/settings singletons.

## Local content và pure gate

```csharp
public sealed record WhatsNewFeature(string TitleKey, string BodyKey);

public sealed record WhatsNewContent(
    string Version,
    string TitleKey,
    string HeroAssetPath,
    IReadOnlyList<WhatsNewFeature> Features);

public static class WhatsNewCatalog
{
    public static WhatsNewContent? Find(string currentVersion);
}

public static class WhatsNewModalState
{
    public static bool ShouldAutoShow(
        WhatsNewState state,
        WhatsNewContent? content);
}
```

`WhatsNewState` chứa đúng các fields ở `data-model.md`. `ShouldAutoShow` không đọc services/clock/network và không mutate last-seen. `WhatsNewContent.Features` bắt buộc có 1–3 rows và mọi title/body/hero keys tồn tại ở cả vi/en; content không đạt được coi là no-content. Settings navigation và Appearance controls cũng phải có đủ vi/en keys trong `I18nStrings.cs`.

## JS exports qua existing `_content/ReTran.UI/build/assets/main.js`

```typescript
export interface AppearanceCssState {
  glass: "off" | "transparent" | "frosted";
  strength: number;
  fit: "fill" | "fit" | "stretch";
  opacity: number;
  fade: boolean;
}

export function applyAppearance(state: AppearanceCssState): void;
export function setWallpaper(
  stream: DotNetStreamReference,
  revision: number,
): Promise<void>;
export function clearWallpaper(): void;
export function disposeAppearance(): void;

export function trapFocus(container: HTMLElement, ownerId: string): void;
export function releaseFocus(ownerId: string): void;
```

- `setWallpaper` đọc stream một lần thành Blob/object URL, revoke URL cũ khi replace/dispose; blur được chọn từ prepared stream, không base64.
- `applyAppearance` chỉ đổi root CSS attributes/tokens; không đổi `data-theme` do theme-manager sở hữu.
- Focus exports quản lý focus containment/restore theo `ownerId`; release idempotent khi modal đã đóng/dispose.

## DI registrations

```csharp
builder.Services.AddSingleton<AppWallpaperStore>();
builder.Services.AddSingleton<IWallpaperStore>(sp =>
    sp.GetRequiredService<AppWallpaperStore>());
builder.Services.AddSingleton<AppWhatsNewUi>();
builder.Services.AddSingleton<IWhatsNewUi>(sp =>
    sp.GetRequiredService<AppWhatsNewUi>());
```

Không tạo thêm `AppSettingsService`, `IAppUpdateService`, `PipelineController`, `SetupCoordinator`, `UpdateCheckService` hoặc `UpdateCoordinator` mới.
