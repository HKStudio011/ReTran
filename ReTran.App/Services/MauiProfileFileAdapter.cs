using System.Diagnostics;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Storage;

namespace ReTran_App.Services;

/// <summary>
/// Implements profile file operations with MAUI file picking, the app export directory and Windows Explorer.
/// Implement thao tác file profile bằng MAUI file picker, thư mục export của app và Windows Explorer.
/// </summary>
internal sealed class MauiProfileFileAdapter : IProfileFileAdapter
{
    private readonly Func<PickOptions, Task<FileResult?>> _pickFile;
    private readonly string _exportDirectory;
    private readonly Action<ProcessStartInfo> _startProcess;

    /// <summary>
    /// Initializes the adapter with replaceable host boundaries for isolated testing.
    /// Khởi tạo adapter với các boundary host có thể thay thế để kiểm thử cô lập.
    /// </summary>
    /// <param name="pickFile">MAUI picker boundary, or <see langword="null"/> for the default picker. Boundary picker MAUI, hoặc <see langword="null"/> để dùng picker mặc định.</param>
    /// <param name="exportDirectory">Export directory, or <see langword="null"/> for the app default. Thư mục export, hoặc <see langword="null"/> để dùng mặc định của app.</param>
    /// <param name="startProcess">Process boundary, or <see langword="null"/> for <see cref="Process.Start(ProcessStartInfo)"/>. Boundary process, hoặc <see langword="null"/> để dùng <see cref="Process.Start(ProcessStartInfo)"/>.</param>
    public MauiProfileFileAdapter(
        Func<PickOptions, Task<FileResult?>>? pickFile = null,
        string? exportDirectory = null,
        Action<ProcessStartInfo>? startProcess = null)
    {
        _pickFile = pickFile ?? (options => FilePicker.Default.PickAsync(options));
        _exportDirectory = exportDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ReTran", "exports");
        _startProcess = startProcess ?? (info => Process.Start(info));
    }

    /// <inheritdoc/>
    public async Task<Stream?> PickImportJsonAsync(string pickerTitle, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        FileResult? file = await _pickFile(new PickOptions
        {
            PickerTitle = pickerTitle,
            FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
            {
                { DevicePlatform.WinUI, new[] { ".json" } },
            }),
        });
        if (file is null) return null;

        ct.ThrowIfCancellationRequested();
        return await file.OpenReadAsync();
    }

    /// <inheritdoc/>
    public async Task<string> WriteExportAsync(
        string suggestedFileName,
        Func<Stream, CancellationToken, Task> writeAsync,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writeAsync);
        Directory.CreateDirectory(_exportDirectory);
        string path = Path.Combine(_exportDirectory, suggestedFileName);
        await using (FileStream stream = File.Create(path))
        {
            await writeAsync(stream, ct);
        }

        return path;
    }

    /// <inheritdoc/>
    public void OpenExportFolder(string exportPath) =>
        _startProcess(new ProcessStartInfo("explorer.exe", $"/select,\"{exportPath}\"")
        {
            UseShellExecute = true,
        });
}
