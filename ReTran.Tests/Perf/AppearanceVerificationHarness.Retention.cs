using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.Appearance;
using ReTran_App.Services.OverlayFeed;
using Color = System.Drawing.Color;
using ImageFormat = System.Drawing.Imaging.ImageFormat;

namespace ReTran.Tests.Perf;

public static partial class AppearanceVerificationHarness
{
    /// <summary>
    /// Runs an A→B→C retention smoke through the real store, scene state and loopback wallpaper endpoint.
    /// Chạy smoke retention A→B→C qua store, scene state và endpoint wallpaper loopback thật.
    /// </summary>
    public static async Task<int> RunRetentionSmokeAsync(string evidenceRoot)
    {
        Directory.CreateDirectory(evidenceRoot);
        string root = Path.Combine(evidenceRoot, "store");
        var store = new AppWallpaperStore(root);
        var state = new OverlayState(store);
        int port = FreeRetentionPort();
        var server = new OverlayFeedServer(state, port);
        var copies = new List<SessionWallpaperCopy>();
        TcpClient? stalled = null;
        IDisposable? sceneLease = null;
        string? fatal = null;
        bool lateBytesAfterReplaceRemoveMatched = false;
        bool currentPreviousReadable = false;
        bool evictedCopyPinnedByObs = false;
        bool deletedAfterObsRelease = false;
        bool sceneAndSessionLeasesReleasedBeforeObs = false;
        int physicalCopiesBeforeObsRelease = 0;
        int physicalCopiesAfterObsRelease = 0;
        try
        {
            WallpaperAssetInfo original = await ImportNoiseWallpaperAsync(store);
            SessionWallpaperCopy first = await store.PrepareSessionCopyAsync(
                original.Id, 0, 101, CancellationToken.None);
            copies.Add(first);
            first.CompleteStart();
            byte[] expectedFirst = await File.ReadAllBytesAsync(first.Path);
            state.Publish(RetentionFrame(101));
            await server.StartAsync(CancellationToken.None);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            stalled = new TcpClient();
            stalled.Client.ReceiveBufferSize = 8190;
            await stalled.ConnectAsync(IPAddress.Loopback, port);
            NetworkStream stalledStream = stalled.GetStream();
            byte[] request = Encoding.ASCII.GetBytes(
                $"GET /appearance/wallpaper?revision=101 HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n");
            await stalledStream.WriteAsync(request);
            string headers = await ReadRetentionHeadersAsync(stalledStream);
            if (!headers.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
                throw new InvalidDataException($"Unexpected wallpaper response: {headers}");
            sceneLease = store.AcquireSessionReference(101)
                ?? throw new InvalidOperationException("Could not acquire the explicit scene lease for A.");

            WallpaperAssetInfo replacement = await ImportSolidWallpaperAsync(store);
            await store.DeleteAsync(original.Id, CancellationToken.None);
            using (var late = await http.GetAsync(
                $"http://127.0.0.1:{port}/appearance/wallpaper?revision=101"))
            {
                lateBytesAfterReplaceRemoveMatched = late.IsSuccessStatusCode
                    && (await late.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(expectedFirst);
            }

            SessionWallpaperCopy second = await store.PrepareSessionCopyAsync(
                replacement.Id, 0, 102, CancellationToken.None);
            copies.Add(second);
            second.CompleteStart();
            state.Publish(RetentionFrame(102));
            SessionWallpaperCopy third = await store.PrepareSessionCopyAsync(
                replacement.Id, 0, 103, CancellationToken.None);
            copies.Add(third);
            await store.DeleteAsync(replacement.Id, CancellationToken.None);
            third.CompleteStart();
            state.Publish(RetentionFrame(103));
            second.Dispose();

            bool evictedReadsRejected = store.AcquireSessionReference(101) is null;
            try
            {
                await using Stream rejected = await store.OpenSessionReadAsync(101, CancellationToken.None);
                evictedReadsRejected = false;
            }
            catch (FileNotFoundException)
            {
            }
            await using (Stream previous = await store.OpenSessionReadAsync(102, CancellationToken.None))
            await using (Stream current = await store.OpenSessionReadAsync(103, CancellationToken.None))
            {
                currentPreviousReadable = previous.CanRead && current.CanRead;
            }

            first.Dispose();
            sceneLease.Dispose();
            sceneAndSessionLeasesReleasedBeforeObs = true;
            evictedCopyPinnedByObs = evictedReadsRejected && File.Exists(first.Path);
            physicalCopiesBeforeObsRelease = Directory.GetFiles(
                Path.Combine(root, "sessions"), "*.png").Length;
            stalled.Dispose();
            stalled = null;
            deletedAfterObsRelease = await WaitForRetentionDelete(first.Path, TimeSpan.FromSeconds(10));
            physicalCopiesAfterObsRelease = Directory.GetFiles(
                Path.Combine(root, "sessions"), "*.png").Length;
        }
        catch (Exception ex)
        {
            fatal = ex.ToString();
        }
        finally
        {
            stalled?.Dispose();
            sceneLease?.Dispose();
            await server.DisposeAsync();
            state.Clear();
            foreach (SessionWallpaperCopy copy in copies) copy.Dispose();
        }

        bool allPassed = fatal is null && lateBytesAfterReplaceRemoveMatched && currentPreviousReadable
            && sceneAndSessionLeasesReleasedBeforeObs && evictedCopyPinnedByObs
            && deletedAfterObsRelease && physicalCopiesBeforeObsRelease == 3
            && physicalCopiesAfterObsRelease == 2;
        string output = Path.Combine(evidenceRoot, "retention-smoke.json");
        await WriteJsonAsync(output, new
        {
            kind = "real AppWallpaperStore + OverlayState + OverlayFeedServer raw HTTP A→B→C retention smoke",
            fatal,
            lateBytesAfterReplaceRemoveMatched,
            currentPreviousReadable,
            sceneAndSessionLeasesReleasedBeforeObs,
            evictedCopyPinnedByObs,
            deletedAfterObsRelease,
            physicalCopiesBeforeObsRelease,
            physicalCopiesAfterObsRelease,
            allPassed,
        });
        Console.WriteLine(output);
        return allPassed ? 0 : 2;
    }

    private static OverlayFrame RetentionFrame(int revision) => new(
        1920, 1080, DateTime.UtcNow,
        [new OverlayBox(0.1, 0.1, 0.3, 0.1, $"session-{revision}", $"session-{revision}")],
        true,
        new OverlayAppearanceSnapshot("frosted", 60, "fill", 25, 8, true, revision, true));

    private static int FreeRetentionPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<WallpaperAssetInfo> ImportNoiseWallpaperAsync(AppWallpaperStore store)
    {
        const int size = 1800;
        using var bitmap = new Bitmap(size, size, PixelFormat.Format24bppRgb);
        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            byte[] pixels = new byte[checked(Math.Abs(data.Stride) * size)];
            new Random(16016).NextBytes(pixels);
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        using var input = new MemoryStream();
        bitmap.Save(input, ImageFormat.Png);
        if (input.Length > 10 * 1024 * 1024)
            throw new InvalidDataException($"Noise fixture exceeded 10 MiB: {input.Length}");
        input.Position = 0;
        return await store.ImportAsync(input, "retention-noise.png", CancellationToken.None);
    }

    private static async Task<WallpaperAssetInfo> ImportSolidWallpaperAsync(AppWallpaperStore store)
    {
        using var bitmap = new Bitmap(3, 2);
        using (Graphics graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.DarkBlue);
        using var input = new MemoryStream();
        bitmap.Save(input, ImageFormat.Png);
        input.Position = 0;
        return await store.ImportAsync(input, "retention-replacement.png", CancellationToken.None);
    }

    private static async Task<string> ReadRetentionHeadersAsync(NetworkStream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var bytes = new List<byte>();
        var single = new byte[1];
        while (bytes.Count <= 16 * 1024)
        {
            int read = await stream.ReadAsync(single.AsMemory(0, 1), timeout.Token);
            if (read == 0) throw new IOException("The wallpaper response closed before its headers completed.");
            bytes.Add(single[0]);
            int count = bytes.Count;
            if (count >= 4 && bytes[count - 4] == '\r' && bytes[count - 3] == '\n'
                && bytes[count - 2] == '\r' && bytes[count - 1] == '\n')
            {
                return Encoding.ASCII.GetString(bytes.ToArray());
            }
        }
        throw new InvalidDataException("Wallpaper response headers exceeded 16 KiB.");
    }

    private static async Task<bool> WaitForRetentionDelete(string path, TimeSpan timeout)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (File.Exists(path))
        {
            if (elapsed.Elapsed >= timeout) return false;
            await Task.Delay(50);
        }
        return true;
    }
}
