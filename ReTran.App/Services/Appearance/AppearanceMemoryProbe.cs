using System.Diagnostics;
using System.Text.Json;

namespace ReTran_App.Services.Appearance;

/// <summary>One actual full-GC memory snapshot emitted only by the opt-in appearance measurement probe.</summary>
internal sealed record AppearanceMemoryGcSample(
    string? Id,
    int ProcessId,
    DateTime TimestampUtc,
    long ManagedBeforeBytes,
    long ManagedAfterBytes,
    long PrivateBytes64,
    long WorkingSet64,
    long TotalAllocatedBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections);

/// <summary>
/// Provides an explicitly compiled-in, file-commanded full-GC probe for disposable performance fixtures.
/// The default and Release App builds exclude this type; no frame-loop instrumentation is used.
/// </summary>
internal static class AppearanceMemoryProbe
{
    private static readonly JsonSerializerOptions ResponseJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    internal static AppearanceMemoryGcSample Collect(string? id)
    {
        long before = GC.GetTotalMemory(forceFullCollection: false);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return new AppearanceMemoryGcSample(
            id,
            Environment.ProcessId,
            DateTime.UtcNow,
            before,
            GC.GetTotalMemory(forceFullCollection: false),
            process.PrivateMemorySize64,
            process.WorkingSet64,
            GC.GetTotalAllocatedBytes(false),
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2));
    }

    internal static async Task RunAsync(string controlPath, CancellationToken cancellationToken)
    {
        string fullPath = Path.GetFullPath(controlPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (directory is null) throw new ArgumentException("The memory probe control path needs a directory.", nameof(controlPath));
        Directory.CreateDirectory(directory);
        string? lastId = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(fullPath))
                {
                    ProbeRequest? request = await ReadRequestAsync(fullPath, cancellationToken);
                    if (request?.Id is { Length: > 0 } id && id != lastId
                        && string.Equals(request.Action, "collect", StringComparison.Ordinal))
                    {
                        lastId = id;
                        AppearanceMemoryGcSample sample = Collect(id);
                        string response = Path.Combine(directory, $"app-memory-response-{id}.json");
                        string temporary = response + ".tmp";
                        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(sample, ResponseJson), cancellationToken);
                        File.Move(temporary, response, overwrite: true);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // A concurrently replaced request is retried on the next bounded poll.
            }
            try
            {
                await Task.Delay(100, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private static async Task<ProbeRequest?> ReadRequestAsync(
        string path, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var reader = new StreamReader(input);
        string content = await reader.ReadToEndAsync(cancellationToken);
        return JsonSerializer.Deserialize<ProbeRequest>(content, ResponseJson);
    }

    private sealed record ProbeRequest(string? Id, string? Action);
}
