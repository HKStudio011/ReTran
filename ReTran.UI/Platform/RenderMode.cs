namespace ReTran.UI.Platform;

/// <summary>
/// Expresses the requested Blazor interactivity independently of built-in render mode types.
/// Thể hiện chế độ tương tác Blazor mong muốn độc lập với các kiểu render mode có sẵn.
/// </summary>
public enum RenderMode
{
    /// <summary>
    /// Interactive Server intent.
    /// Ý định dùng Interactive Server.
    /// </summary>
    Server,

    /// <summary>
    /// Interactive WebAssembly intent.
    /// Ý định dùng Interactive WebAssembly.
    /// </summary>
    WebAssembly,

    /// <summary>
    /// Interactive Auto intent.
    /// Ý định dùng Interactive Auto.
    /// </summary>
    Auto,
}
