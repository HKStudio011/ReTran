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
- `DeleteAsync` idempotent cho source asset đã biết và không nhận arbitrary path. Replace/remove chỉ xóa source/prepared variants sau settings update; API này không được xóa immutable session copies mà capture/OBS còn sở hữu.

App implementation `AppWallpaperStore` có thêm App-only API không nằm trong UI contract:

```csharp
internal Task<PreparedWallpaperAsset> PrepareAsync(
    string assetId,
    int blur,
    CancellationToken cancellationToken);

internal Task<SessionWallpaperCopy> PrepareSessionCopyAsync(
    string assetId,
    int blur,
    int revision,
    CancellationToken cancellationToken);

internal Task<Stream> OpenSessionReadAsync(
    int revision,
    CancellationToken cancellationToken);

internal sealed record PreparedWallpaperAsset(
    string AssetId,
    int Width,
    int Height,
    int Blur,
    string Path);

internal sealed record SessionWallpaperCopy(
    int Revision,
    long LengthBytes,
    string Path);
```

`PipelineController` gọi `PrepareSessionCopyAsync` trước `core.start`; mỗi session copy là immutable PNG ≤64 MiB keyed bằng `AppearanceRevision`. `SessionWallpaperCopy.Path` chỉ được App gửi cho Core như read-only input; không đưa path vào UI DTO, `OverlayFrame` hay OBS. Feed chỉ gọi `OpenSessionReadAsync(revision)` sau khi xác nhận revision của frame, không mở source bằng asset id/blur.

Session-copy resolver giữ tối đa current + previous session copies cho late reads. Copy rời retention window thì ngừng nhận read/session mới và chỉ bị physical-delete sau khi scene/session references cùng open OBS responses kết thúc. Replace/remove không thay bytes hoặc xóa active copy.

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
- `applyAppearance` chỉ đổi root CSS attributes/tokens; không đổi `data-theme` hoặc `retran-theme` do theme-manager/localStorage sở hữu. Stored Light/Dark/System preference phải được giữ qua Appearance init/apply/reload; chỉ thiếu preference mới fallback System. Preservation tests seed storage ở theme/UI layer và kiểm tra cả `applyAppearance` lẫn theme init, không đặt tests này trong `AppSettingsServiceTests`.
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
