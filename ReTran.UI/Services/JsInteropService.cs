using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace ReTran_App.Services;

/// <summary>
/// Bridges .NET and the WebView JavaScript module.
/// Cầu nối giữa .NET và module JavaScript trong WebView.
/// </summary>
public class JsInteropService : IAsyncDisposable
{
    private Lazy<Task<IJSObjectReference>>? moduleTask;
    private IJSRuntime? jsRuntime;
    private long appearanceOwner;

    /// <summary>
    /// Whether the WebView is ready for JS interop.
    /// WebView đã sẵn sàng cho JS interop hay chưa.
    /// </summary>
    public bool IsWebViewReady { get; private set; } = false;
    /// <summary>
    /// Raised when the WebView becomes ready.
    /// Được kích hoạt khi WebView trở nên sẵn sàng.
    /// </summary>
    public event Action? OnWebViewReady;

    /// <summary>
    /// Marks the WebView as ready and notifies subscribers.
    /// Đánh dấu WebView đã sẵn sàng và thông báo cho subscriber.
    /// </summary>
    public void NotifyWebViewReady()
    {
        IsWebViewReady = true;
        OnWebViewReady?.Invoke();
    }

    /// <summary>
    /// Initializes the service with the JS runtime.
    /// Khởi tạo service với JS runtime.
    /// </summary>
    /// <param name="runtime">The Blazor JS runtime. JS runtime của Blazor.</param>
    public void Initialize(IJSRuntime runtime)
    {
        jsRuntime = runtime;
        moduleTask = new(() =>
            jsRuntime.InvokeAsync<IJSObjectReference>("import", "./_content/ReTran.UI/build/assets/main.js").AsTask());
    }

    /// <summary>
    /// Invokes a JavaScript function without a return value.
    /// Gọi một hàm JavaScript không có giá trị trả về.
    /// </summary>
    /// <param name="method">The exported function name. Tên hàm được export.</param>
    /// <param name="args">Arguments passed to the function. Tham số truyền cho hàm.</param>
    public async ValueTask InvokeVoidAsync(string method, params object[] args)
    {
        if (!IsWebViewReady || jsRuntime == null || moduleTask == null) return;
        var module = await moduleTask.Value;
        await module.InvokeVoidAsync(method, args);
    }

    /// <summary>
    /// Invokes a JavaScript function and returns its result.
    /// Gọi một hàm JavaScript và trả về kết quả.
    /// </summary>
    /// <typeparam name="T">The expected result type. Kiểu kết quả mong đợi.</typeparam>
    /// <param name="method">The exported function name. Tên hàm được export.</param>
    /// <param name="args">Arguments passed to the function. Tham số truyền cho hàm.</param>
    /// <returns>The JS result value. Giá trị kết quả từ JS.</returns>
    public async ValueTask<T> InvokeAsync<T>(string method, params object[] args)
    {
        if (!IsWebViewReady || jsRuntime == null || moduleTask == null) return default!;
        var module = await moduleTask.Value;
        return await module.InvokeAsync<T>(method, args);
    }

    /// <summary>
    /// Returns the viewport dimensions as [width, height], or <see langword="null"/>
    /// when the web view is not ready yet.
    /// Trả về kích thước viewport dạng [width, height], hoặc <see langword="null"/>
    /// khi web view chưa sẵn sàng.
    /// </summary>
    /// <returns>The viewport size as a two-element array, or <see langword="null"/>. Kích thước viewport dạng mảng hai phần tử, hoặc <see langword="null"/>.</returns>
    public async ValueTask<double[]?> GetViewportSizeAsync()
    {
        if (!IsWebViewReady || jsRuntime == null || moduleTask == null) return null;
        var module = await moduleTask.Value;
        return await module.InvokeAsync<double[]>("getViewportSize");
    }

    /// <summary>Sets the UI theme (light/dark/system) via the Vite module. Đặt theme giao diện (sáng/tối/theo hệ thống) qua module Vite.</summary>
    public async ValueTask SetThemeAsync(string theme) => await InvokeVoidAsync("setTheme", theme);

    /// <summary>Sets the accent color pair via the Vite module. Đặt cặp màu nhấn qua module Vite.</summary>
    public async ValueTask SetColorAsync(string colorId) => await InvokeVoidAsync("setColor", colorId);

    /// <summary>
    /// Toggles light/dark and returns the resolved theme (<c>"light"</c> or <c>"dark"</c>).
    /// Đảo sáng/tối và trả về theme đã áp (<c>"light"</c> hoặc <c>"dark"</c>).
    /// </summary>
    public async ValueTask<string?> ToggleThemeAsync() => await InvokeAsync<string?>("toggleTheme");

    /// <summary>Reads the persisted theme setting ("light", "dark" or "system"). Đọc theme đã lưu.</summary>
    public async ValueTask<string?> GetThemeSettingAsync() => await InvokeAsync<string?>("getThemeSetting");

    /// <summary>
    /// Applies sanitized Glass and wallpaper CSS state without changing theme ownership.
    /// Áp trạng thái CSS Glass và wallpaper đã chuẩn hóa mà không thay quyền sở hữu theme.
    /// </summary>
    /// <param name="settings">Appearance settings to sanitize and map. Cài đặt appearance cần chuẩn hóa và ánh xạ.</param>
    public async ValueTask ApplyAppearanceAsync(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings current = AppearanceRules.SanitizeAppearance(settings);
        await InvokeVoidAsync("applyAppearance", new
        {
            glass = current.AppearanceGlass,
            strength = current.AppearanceGlassStrength,
            fit = current.WallpaperFit,
            opacity = current.WallpaperOpacity,
            fade = current.WallpaperFade,
        });
    }

    /// <summary>
    /// Streams one prepared wallpaper PNG to the WebView and closes the supplied stream after the transfer.
    /// Truyền một PNG wallpaper đã chuẩn bị tới WebView và đóng stream được cung cấp sau khi truyền.
    /// </summary>
    /// <param name="stream">Readable prepared PNG stream owned by the caller. Stream PNG đã chuẩn bị, có thể đọc và do caller sở hữu.</param>
    /// <param name="revision">Appearance revision associated with this preview. Revision appearance gắn với preview này.</param>
    public async ValueTask SetWallpaperAsync(Stream stream, int revision)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reference = new DotNetStreamReference(stream);
        await InvokeVoidAsync("setWallpaper", reference, revision);
    }

    /// <summary>Clears the WebView wallpaper and revokes its object URL. Xóa wallpaper WebView và thu hồi object URL.</summary>
    public async ValueTask ClearWallpaperAsync() => await InvokeVoidAsync("clearWallpaper");

    /// <summary>
    /// Claims a process-wide appearance owner ID that invalidates older Settings owners.
    /// Tạo owner ID appearance toàn tiến trình, vô hiệu hóa các Settings owner cũ hơn.
    /// </summary>
    /// <returns>A monotonically increasing owner ID. Owner ID tăng đơn điệu.</returns>
    public long ClaimAppearanceOwner() => Interlocked.Increment(ref appearanceOwner);

    /// <summary>
    /// Checks whether an owner still represents the latest Settings appearance lifecycle.
    /// Kiểm tra owner có còn đại diện lifecycle appearance mới nhất của Settings hay không.
    /// </summary>
    /// <param name="owner">The owner ID to validate. Owner ID cần kiểm tra.</param>
    /// <returns><see langword="true"/> only for the latest owner. Chỉ <see langword="true"/> cho owner mới nhất.</returns>
    public bool IsAppearanceOwner(long owner) => Volatile.Read(ref appearanceOwner) == owner;

    /// <summary>
    /// Applies appearance CSS only when the supplied owner is still current.
    /// Chỉ áp CSS appearance khi owner được cung cấp vẫn còn hiệu lực.
    /// </summary>
    /// <param name="settings">Appearance settings to sanitize and map. Cài đặt appearance cần chuẩn hóa và ánh xạ.</param>
    /// <param name="owner">The claimed Settings owner ID. Owner ID đã claim của Settings.</param>
    public async ValueTask ApplyOwnedAppearanceAsync(AppSettings settings, long owner)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsAppearanceOwner(owner)) return;
        AppSettings current = AppearanceRules.SanitizeAppearance(settings);
        await InvokeVoidAsync("applyAppearance", new
        {
            glass = current.AppearanceGlass,
            strength = current.AppearanceGlassStrength,
            fit = current.WallpaperFit,
            opacity = current.WallpaperOpacity,
            fade = current.WallpaperFade,
        }, owner);
    }

    /// <summary>
    /// Streams wallpaper only while the supplied owner remains current and closes the stream after transfer.
    /// Chỉ truyền wallpaper khi owner được cung cấp còn hiệu lực và đóng stream sau khi truyền.
    /// </summary>
    /// <param name="stream">Readable prepared PNG stream owned by the caller. Stream PNG đã chuẩn bị, có thể đọc và do caller sở hữu.</param>
    /// <param name="revision">Appearance revision associated with this preview. Revision appearance gắn với preview này.</param>
    /// <param name="owner">The claimed Settings owner ID. Owner ID đã claim của Settings.</param>
    public async ValueTask SetOwnedWallpaperAsync(Stream stream, int revision, long owner)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!IsAppearanceOwner(owner))
        {
            await stream.DisposeAsync();
            return;
        }
        using var reference = new DotNetStreamReference(stream);
        await InvokeVoidAsync("setWallpaper", reference, revision, owner);
    }

    /// <summary>
    /// Clears wallpaper only while the supplied owner remains current.
    /// Chỉ xóa wallpaper khi owner được cung cấp còn hiệu lực.
    /// </summary>
    /// <param name="owner">The claimed Settings owner ID. Owner ID đã claim của Settings.</param>
    public async ValueTask ClearOwnedWallpaperAsync(long owner)
    {
        if (!IsAppearanceOwner(owner)) return;
        await InvokeVoidAsync("clearWallpaper", owner);
    }

    /// <summary>Copies text to the system clipboard. Sao chép văn bản vào clipboard hệ thống.</summary>
    public async ValueTask CopyTextAsync(string text) => await InvokeVoidAsync("copyText", text);

    /// <summary>Reads the persisted UI language from WebView storage. Đọc ngôn ngữ UI đã lưu trong WebView storage.</summary>
    public async ValueTask<string?> GetLangAsync() => await InvokeAsync<string?>("getLang");

    /// <summary>Persists the UI language to WebView storage. Lưu ngôn ngữ UI vào WebView storage.</summary>
    public async ValueTask SetLangAsync(string lang) => await InvokeVoidAsync("setLang", lang);

    /// <summary>Contains keyboard focus inside a modal under an owner ID. Giữ focus bàn phím trong một modal theo owner ID.</summary>
    /// <param name="container">The modal element that owns focus containment. Phần tử modal sở hữu focus containment.</param>
    /// <param name="ownerId">The stable owner ID used to release this trap. Owner ID ổn định dùng để giải phóng trap này.</param>
    public async ValueTask TrapFocusAsync(ElementReference container, string ownerId) =>
        await InvokeVoidAsync("trapFocus", container, ownerId);

    /// <summary>Releases an owned focus trap and restores a connected trigger. Giải phóng focus trap theo owner và khôi phục trigger nếu còn kết nối.</summary>
    /// <param name="ownerId">The owner ID passed to <see cref="TrapFocusAsync"/>. Owner ID đã truyền cho <see cref="TrapFocusAsync"/>.</param>
    public async ValueTask ReleaseFocusAsync(string ownerId) =>
        await InvokeVoidAsync("releaseFocus", ownerId);

    /// <summary>
    /// Disposes the imported JS module.
    /// Giải phóng module JS đã import.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (IsWebViewReady && moduleTask != null && moduleTask.IsValueCreated)
        {
            var module = await moduleTask.Value;
            try
            {
                await module.InvokeVoidAsync("disposeAppearance");
            }
            finally
            {
                await module.DisposeAsync();
            }
        }
    }
}
