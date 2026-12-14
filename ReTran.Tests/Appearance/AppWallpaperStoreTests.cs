using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.ExceptionServices;
using ReTran_App;
using ReTran_App.Services;
using ReTran.UI;
using Color = System.Drawing.Color;
using ImageFormat = System.Drawing.Imaging.ImageFormat;

namespace ReTran.Tests.Appearance;

public class AppWallpaperStoreTests
{
    private const int MaxInputBytes = 10 * 1024 * 1024;
    private const long MaxPngBytes = 64L * 1024 * 1024;
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    [Fact]
    public void WallpaperAssetInfo_Constructor_ExposesExactMetadata()
    {
        const string id = "0123456789abcdef0123456789abcdef";
        var info = new WallpaperAssetInfo(id, 640, 480, 12345, "image/png");

        Assert.True(typeof(WallpaperAssetInfo).IsSealed);
        Assert.Equal(typeof(UiAssembly).Assembly, typeof(WallpaperAssetInfo).Assembly);
        Assert.Equal(
            new[] { "ContentType", "Height", "Id", "LengthBytes", "Width" },
            typeof(WallpaperAssetInfo).GetProperties().Select(property => property.Name).Order().ToArray());
        Assert.Equal(id, info.Id);
        Assert.Equal(640, info.Width);
        Assert.Equal(480, info.Height);
        Assert.Equal(12345, info.LengthBytes);
        Assert.Equal("image/png", info.ContentType);
        Assert.Equal(info with { }, info);
    }

    [Fact]
    public void WallpaperStoreContract_ExposesExactPortableStreamSurface()
    {
        Type contract = typeof(IWallpaperStore);
        MethodInfo[] methods = contract.GetMethods();

        Assert.Equal(typeof(UiAssembly).Assembly, contract.Assembly);
        Assert.Equal(3, methods.Length);
        AssertMethod(
            methods.Single(method => method.Name == "ImportAsync"),
            typeof(Task<WallpaperAssetInfo>),
            typeof(Stream), typeof(string), typeof(CancellationToken));
        AssertMethod(
            methods.Single(method => method.Name == "OpenReadAsync"),
            typeof(Task<Stream>),
            typeof(string), typeof(int), typeof(CancellationToken));
        AssertMethod(
            methods.Single(method => method.Name == "DeleteAsync"),
            typeof(Task),
            typeof(string), typeof(CancellationToken));
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    public async Task ImportAsync_ValidPngOrJpeg_NormalizesAndReturnsCallerOwnedReadOnlyPng(string format)
    {
        using var fx = new WallpaperStoreFixture();
        byte[] input = CreateImage(7, 5, format);

        WallpaperAssetInfo info = await fx.Store.ImportAsync(
            new MemoryStream(input, writable: false), $"sample.{format}", CancellationToken.None);

        Assert.Matches("^[0-9a-f]{32}$", info.Id);
        Assert.Equal(7, info.Width);
        Assert.Equal(5, info.Height);
        Assert.Equal("image/png", info.ContentType);
        Assert.InRange(info.LengthBytes, 1, MaxPngBytes);
        string source = fx.FindSourcePath(info.Id);
        byte[] sourceBytes = await File.ReadAllBytesAsync(source);
        Assert.Equal(info.LengthBytes, sourceBytes.LongLength);
        AssertPng(sourceBytes, 7, 5);
        await using Stream opened = await fx.Store.OpenReadAsync(info.Id, 0, CancellationToken.None);
        Assert.True(opened.CanRead);
        Assert.False(opened.CanWrite);
        AssertPng(await ReadAllBytesAsync(opened), 7, 5);
    }

    [Fact]
    public async Task ImportAsync_WrongSignature_RejectsAndLeavesNoFiles()
    {
        using var fx = new WallpaperStoreFixture();
        byte[] gifNamedPng = [71, 73, 70, 56, 57, 97, 1, 0, 1, 0, 0, 0, 0];

        await Assert.ThrowsAsync<InvalidDataException>(() => fx.Store.ImportAsync(
            new MemoryStream(gifNamedPng, writable: false), "pretend.png", CancellationToken.None));

        Assert.Empty(fx.AllFiles());
    }

    [Fact]
    public async Task ImportAsync_InputAbove10MiB_RejectsBeforeCreatingAnAsset()
    {
        using var fx = new WallpaperStoreFixture();
        byte[] validPng = CreateImage(1, 1, "png");
        byte[] oversized = new byte[MaxInputBytes + 1];
        validPng.CopyTo(oversized, 0);

        await Assert.ThrowsAsync<InvalidDataException>(() => fx.Store.ImportAsync(
            new MemoryStream(oversized, writable: false), "oversized.png", CancellationToken.None));

        Assert.Empty(fx.AllFiles());
    }

    [Theory]
    [InlineData(4097, 1)]
    [InlineData(1, 4097)]
    public async Task ImportAsync_DecodedDimensionAbove4096_RejectsAndLeavesNoFiles(int width, int height)
    {
        using var fx = new WallpaperStoreFixture();
        byte[] input = CreateImage(width, height, "png");
        Assert.True(input.Length <= MaxInputBytes);

        await Assert.ThrowsAsync<InvalidDataException>(() => fx.Store.ImportAsync(
            new MemoryStream(input, writable: false), "dimensions.png", CancellationToken.None));

        Assert.Empty(fx.AllFiles());
    }

    [Theory]
    [InlineData("png", 4097, 1)]
    [InlineData("png", 1, 4097)]
    [InlineData("jpeg", 4097, 1)]
    [InlineData("jpeg", 1, 4097)]
    public async Task ImportAsync_HeaderOnlyOversizeDimensions_RejectsBeforeDecode(
        string format, int width, int height)
    {
        using var fx = new WallpaperStoreFixture();
        byte[] input = format == "png"
            ? CreatePngHeader(width, height)
            : CreateJpegSofHeader(width, height);
        Assert.InRange(input.Length, 1, 64);

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fx.Store.ImportAsync(new MemoryStream(input, writable: false),
                $"dimensions.{format}", CancellationToken.None));

        Assert.Contains("dimensions", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fx.AllFiles());
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    public async Task ImportAsync_MalformedOrTruncatedDimensionHeader_RejectsAsInvalidData(string format)
    {
        using var fx = new WallpaperStoreFixture();
        byte[] input = format == "png"
            ? [.. PngSignature, 0, 0, 0, 13, 73, 72, 68, 82]
            : [0xff, 0xd8, 0xff, 0xc0, 0, 1];

        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fx.Store.ImportAsync(new MemoryStream(input, writable: false),
                $"truncated.{format}", CancellationToken.None));

        Assert.Contains("header", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fx.AllFiles());
    }

    [Fact]
    public async Task PrepareAsync_NormalizedSourceAbove64MiB_RejectsWithoutEvictingValidVariant()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 3, 3);
        PreparedAsset existing = await fx.PrepareAsync(info.Id, 0);
        string source = fx.FindSourcePath(info.Id, existing.Path);
        byte[] preparedBytes = await File.ReadAllBytesAsync(existing.Path);
        MakeOversizedPng(source);

        await Assert.ThrowsAsync<InvalidDataException>(() => fx.PrepareAsync(info.Id, 1));

        Assert.True(new FileInfo(source).Length > MaxPngBytes);
        Assert.Equal(preparedBytes, await File.ReadAllBytesAsync(existing.Path));
    }

    [Fact]
    public async Task OpenReadAsync_PreparedPngAbove64MiB_RejectsInsteadOfServingIt()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 4, 4);
        PreparedAsset prepared = await fx.PrepareAsync(info.Id, 0);
        MakeOversizedPng(prepared.Path);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fx.Store.OpenReadAsync(info.Id, 0, CancellationToken.None));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("bad-signature")]
    public async Task OpenReadAsync_CorruptPreparedPng_ThrowsInvalidDataInsteadOfServingBytes(string corruption)
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 4, 4);
        PreparedAsset prepared = await fx.PrepareAsync(info.Id, 0);
        byte[] validBytes = await File.ReadAllBytesAsync(prepared.Path);
        AssertPng(validBytes, 4, 4);

        if (corruption == "truncated")
        {
            using var stream = new FileStream(prepared.Path, FileMode.Open, FileAccess.Write, FileShare.None);
            stream.SetLength(validBytes.LongLength / 2);
        }
        else
        {
            byte[] corruptBytes = (byte[])validBytes.Clone();
            corruptBytes[0] = 0;
            corruptBytes[1] = 0;
            await File.WriteAllBytesAsync(prepared.Path, corruptBytes);
        }
        Assert.NotEqual(validBytes, await File.ReadAllBytesAsync(prepared.Path));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fx.Store.OpenReadAsync(info.Id, 0, CancellationToken.None));
    }

    [Fact]
    public async Task ImportAsync_InvalidReplacementCandidate_PreservesExistingSourceAndPreparedBytes()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo original = await ImportPngAsync(fx, 8, 6);
        PreparedAsset prepared = await fx.PrepareAsync(original.Id, 0);
        string source = fx.FindSourcePath(original.Id, prepared.Path);
        Dictionary<string, byte[]> before = fx.SnapshotFiles();

        await Assert.ThrowsAsync<InvalidDataException>(() => fx.Store.ImportAsync(
            new MemoryStream([0, 1, 2, 3, 4], writable: false), "replacement.png", CancellationToken.None));

        Dictionary<string, byte[]> after = fx.SnapshotFiles();
        Assert.Equal(before.Keys.Order().ToArray(), after.Keys.Order().ToArray());
        foreach (string path in before.Keys) Assert.Equal(before[path], after[path]);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(prepared.Path));
        await using Stream opened = await fx.Store.OpenReadAsync(original.Id, 0, CancellationToken.None);
        Assert.Equal(before[fx.RelativePath(prepared.Path)], await ReadAllBytesAsync(opened));
    }

    [Fact]
    public async Task DeleteAsync_ReplacedSource_RemovesOnlyOldAssetAndKeepsNewAssetReadable()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo original = await ImportPngAsync(fx, 8, 6);
        byte[] replacementInput = CreateImage(9, 7, "jpeg");
        WallpaperAssetInfo replacement = await fx.Store.ImportAsync(
            new MemoryStream(replacementInput, writable: false), "replacement.jpg", CancellationToken.None);
        string oldSource = fx.FindSourcePath(original.Id);
        string newSource = fx.FindSourcePath(replacement.Id);

        Assert.NotEqual(original.Id, replacement.Id);
        Assert.True(File.Exists(oldSource));
        await fx.Store.DeleteAsync(original.Id, CancellationToken.None);

        Assert.False(File.Exists(oldSource));
        Assert.True(File.Exists(newSource));
        await using Stream opened = await fx.Store.OpenReadAsync(replacement.Id, 0, CancellationToken.None);
        AssertPng(await ReadAllBytesAsync(opened), 9, 7);
    }

    [Fact]
    public async Task DeleteAsync_KnownSource_IsIdempotentAndRemovesSourceAndPreparedVariantsOnly()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 5, 5);
        PreparedAsset first = await fx.PrepareAsync(info.Id, 0);
        PreparedAsset second = await fx.PrepareAsync(info.Id, 1);
        string source = fx.FindSourcePath(info.Id, first.Path, second.Path);
        string unrelated = Path.Combine(fx.Root, "keep.txt");
        await File.WriteAllTextAsync(unrelated, "do not delete");

        await fx.Store.DeleteAsync(info.Id, CancellationToken.None);
        await fx.Store.DeleteAsync(info.Id, CancellationToken.None);

        Assert.False(File.Exists(source));
        Assert.False(File.Exists(first.Path));
        Assert.False(File.Exists(second.Path));
        Assert.Equal("do not delete", await File.ReadAllTextAsync(unrelated));
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            fx.Store.OpenReadAsync(info.Id, 0, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteAsync_PreparedDeleteFailure_KeepsRollbackSourceReadableAndRetriesCleanup()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 5, 5);
        PreparedAsset first = await fx.PrepareAsync(info.Id, 0);
        PreparedAsset second = await fx.PrepareAsync(info.Id, 1);
        string source = fx.FindSourcePath(info.Id, first.Path, second.Path);
        var denyDelete = new FileStream(second.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                fx.Store.DeleteAsync(info.Id, CancellationToken.None));

            Assert.True(File.Exists(source), "The persisted rollback baseline must retain its source asset.");
            await using Stream rollbackPreview = await fx.Store.OpenReadAsync(
                info.Id, 0, CancellationToken.None);
            AssertPng(await ReadAllBytesAsync(rollbackPreview), 5, 5);
        }
        finally
        {
            denyDelete.Dispose();
        }

        await fx.Store.DeleteAsync(info.Id, CancellationToken.None);

        Assert.False(File.Exists(source));
        Assert.False(File.Exists(first.Path));
        Assert.False(File.Exists(second.Path));
    }

    [Fact]
    public async Task OpenReadAsync_MissingSource_ThrowsFileNotFound()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 2, 2);
        string source = fx.FindSourcePath(info.Id);
        File.Delete(source);

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            fx.Store.OpenReadAsync(info.Id, 0, CancellationToken.None));
    }

    [Fact]
    public async Task OpenReadAsync_CorruptSource_ThrowsInvalidDataInsteadOfServingBytes()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 2, 2);
        string source = fx.FindSourcePath(info.Id);
        await File.WriteAllBytesAsync(source, [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3]);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fx.Store.OpenReadAsync(info.Id, 0, CancellationToken.None));
    }

    [Theory]
    [InlineData("../outside.png")]
    [InlineData("..\\outside.png")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("not-a-guid")]
    [InlineData("")]
    public async Task OpenReadAndDelete_InvalidOrTraversalId_RejectWithoutTouchingOutsideFile(string assetId)
    {
        using var fx = new WallpaperStoreFixture();
        string? sentinelPath = null;
        byte[]? sentinelBytes = null;
        if (assetId is "../outside.png" or "..\\outside.png")
        {
            sentinelPath = Path.Combine(fx.SandboxRoot, "outside.png");
            string resolvedTarget = Path.GetFullPath(Path.Combine(fx.Root, assetId));
            Assert.Equal(Path.GetFullPath(sentinelPath), resolvedTarget);
            sentinelBytes = CreateImage(2, 2, "png");
            await File.WriteAllBytesAsync(sentinelPath, sentinelBytes);
        }

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fx.Store.OpenReadAsync(assetId, 0, CancellationToken.None));
        if (sentinelPath is not null)
            Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(sentinelPath));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fx.Store.DeleteAsync(assetId, CancellationToken.None));
        if (sentinelPath is not null)
            Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(sentinelPath));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(25)]
    [InlineData(int.MaxValue)]
    public async Task OpenReadAsync_InvalidBlur_ThrowsArgumentException(int blur)
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 2, 2);
        string[] before = fx.AllFiles();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fx.Store.OpenReadAsync(info.Id, blur, CancellationToken.None));

        Assert.Equal(before, fx.AllFiles());
    }

    [Fact]
    public async Task ImportAsync_FileNamePath_CannotChooseDestinationOrOverwriteCallerFile()
    {
        using var fx = new WallpaperStoreFixture();
        byte[] input = CreateImage(6, 4, "png");
        string callerPath = Path.Combine(fx.OutsideRoot, "caller-input.png");
        await File.WriteAllBytesAsync(callerPath, input);
        await using FileStream caller = new(callerPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        WallpaperAssetInfo info = await fx.Store.ImportAsync(caller, callerPath, CancellationToken.None);

        Assert.Equal(input, await File.ReadAllBytesAsync(callerPath));
        Assert.DoesNotContain('.', info.Id);
        Assert.DoesNotContain('/', info.Id);
        Assert.DoesNotContain('\\', info.Id);
        string source = fx.FindSourcePath(info.Id);
        string fullSource = Path.GetFullPath(source);
        Assert.StartsWith(fx.RootWithSeparator, fullSource, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(Path.GetFullPath(callerPath), fullSource);
    }

    [Fact]
    public async Task PrepareAsync_ThirdVariant_EvictsLeastRecentlyUsedAndKeepsOnlyTwo()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 12, 9);
        PreparedAsset zero = await fx.PrepareAsync(info.Id, 0);
        PreparedAsset one = await fx.PrepareAsync(info.Id, 1);
        await using (Stream touched = await fx.Store.OpenReadAsync(info.Id, 0, CancellationToken.None))
        {
            AssertPng(await ReadAllBytesAsync(touched), 12, 9);
        }

        PreparedAsset two = await fx.PrepareAsync(info.Id, 2);

        Assert.False(File.Exists(one.Path));
        Assert.True(File.Exists(zero.Path));
        Assert.True(File.Exists(two.Path));
        Assert.Equal(0, zero.Blur);
        Assert.Equal(2, two.Blur);
        Assert.Equal(info.Id, two.AssetId);
        Assert.Equal(12, two.Width);
        Assert.Equal(9, two.Height);
        string source = fx.FindSourcePath(info.Id, zero.Path, one.Path, two.Path);
        Assert.Equal(2, fx.PreparedPngFiles(info.Id, source).Length);
    }

    [Fact]
    public async Task PrepareAsync_DiscoveredCacheHit_TrimsToTwoUsingTouchedRecency()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 6, 5);
        PreparedAsset zero = await fx.PrepareAsync(info.Id, 0);
        PreparedAsset one = await fx.PrepareAsync(info.Id, 1);
        string twoPath = PreparedPathFor(zero, 2);
        File.Copy(one.Path, twoPath);
        var timestamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(zero.Path, timestamp);
        File.SetLastWriteTimeUtc(one.Path, timestamp.AddSeconds(1));
        File.SetLastWriteTimeUtc(twoPath, timestamp.AddSeconds(2));
        byte[] zeroBytes = await File.ReadAllBytesAsync(zero.Path);
        byte[] twoBytes = await File.ReadAllBytesAsync(twoPath);
        fx.RestartStore();

        PreparedAsset hit = await fx.PrepareAsync(info.Id, 0);

        Assert.Equal(zero.Path, hit.Path);
        Assert.True(File.Exists(zero.Path));
        Assert.False(File.Exists(one.Path));
        Assert.True(File.Exists(twoPath));
        Assert.Equal(zeroBytes, await File.ReadAllBytesAsync(zero.Path));
        Assert.Equal(twoBytes, await File.ReadAllBytesAsync(twoPath));
        string source = fx.FindSourcePath(info.Id, zero.Path, one.Path, twoPath);
        Assert.Equal(
            new[] { zero.Path, twoPath }.Select(Path.GetFullPath).Order().ToArray(),
            fx.PreparedPngFiles(info.Id, source).Select(Path.GetFullPath).Order().ToArray());
    }

    [Fact]
    public async Task PrepareAsync_ThirdVariantPublishFailure_PreservesBothVariantsAndLeavesNoTemp()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 6, 5);
        PreparedAsset zero = await fx.PrepareAsync(info.Id, 0);
        PreparedAsset one = await fx.PrepareAsync(info.Id, 1);
        Dictionary<string, byte[]> before = fx.SnapshotFiles();
        string blockedDestination = PreparedPathFor(zero, 2);
        Directory.CreateDirectory(blockedDestination);

        await Assert.ThrowsAsync<IOException>(() => fx.PrepareAsync(info.Id, 2));

        Dictionary<string, byte[]> after = fx.SnapshotFiles();
        Assert.Equal(before.Keys.Order().ToArray(), after.Keys.Order().ToArray());
        foreach (string path in before.Keys) Assert.Equal(before[path], after[path]);
        Assert.Equal(before[fx.RelativePath(zero.Path)], await File.ReadAllBytesAsync(zero.Path));
        Assert.Equal(before[fx.RelativePath(one.Path)], await File.ReadAllBytesAsync(one.Path));
        Assert.Empty(Directory.EnumerateFiles(fx.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OpenReadAsync_ConcurrentDelete_OpensBeforeDeleteAndReturnedStreamRemainsReadable()
    {
        using var fx = new WallpaperStoreFixture();
        WallpaperAssetInfo info = await ImportPngAsync(fx, 6, 5);
        PreparedAsset prepared = await fx.PrepareAsync(info.Id, 0);
        byte[] expected = await File.ReadAllBytesAsync(prepared.Path);
        using var coordination = new PauseSecondPostContext();
        Task<Stream> readTask = Task.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(coordination);
            try
            {
                return fx.Store.OpenReadAsync(info.Id, 0, CancellationToken.None);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        });

        try
        {
            Task signaled = await Task.WhenAny(coordination.Paused, readTask)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(
                ReferenceEquals(coordination.Paused, signaled),
                $"Read completed before the controlled pause (posts {coordination.PostCount}, status {readTask.Status}).");
            Task deleteTask = fx.Store.DeleteAsync(info.Id, CancellationToken.None);
            coordination.Resume();
            await using Stream opened = await readTask.WaitAsync(TimeSpan.FromSeconds(10));
            await deleteTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(expected, await ReadAllBytesAsync(opened));
        }
        finally
        {
            coordination.Resume();
        }
    }

    private static string PreparedPathFor(PreparedAsset prepared, int blur) =>
        Path.Combine(
            Path.GetDirectoryName(prepared.Path) ?? throw new InvalidOperationException("Prepared path has no parent."),
            $"{prepared.AssetId}.{blur}.png");

    private static void AssertMethod(MethodInfo method, Type returnType, params Type[] parameterTypes)
    {
        Assert.Equal(returnType, method.ReturnType);
        Assert.Equal(parameterTypes, method.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
    }

    private static async Task<WallpaperAssetInfo> ImportPngAsync(
        WallpaperStoreFixture fx, int width, int height)
    {
        byte[] input = CreateImage(width, height, "png");
        return await fx.Store.ImportAsync(
            new MemoryStream(input, writable: false), "source.png", CancellationToken.None);
    }

    private static byte[] CreatePngHeader(int width, int height)
    {
        byte[] header = new byte[24];
        PngSignature.CopyTo(header, 0);
        header[11] = 13;
        header[12] = 73;
        header[13] = 72;
        header[14] = 68;
        header[15] = 82;
        WriteBigEndian(header, 16, width);
        WriteBigEndian(header, 20, height);
        return header;
    }

    private static byte[] CreateJpegSofHeader(int width, int height)
    {
        byte[] header =
        [
            0xff, 0xd8, 0xff, 0xc0, 0, 11, 8, 0, 0, 0, 0, 1, 1, 0x11, 0,
        ];
        WriteBigEndian16(header, 7, height);
        WriteBigEndian16(header, 9, width);
        return header;
    }

    private static void WriteBigEndian16(byte[] destination, int offset, int value)
    {
        destination[offset] = (byte)(value >> 8);
        destination[offset + 1] = (byte)value;
    }

    private static void WriteBigEndian(byte[] destination, int offset, int value)
    {
        destination[offset] = (byte)(value >> 24);
        destination[offset + 1] = (byte)(value >> 16);
        destination[offset + 2] = (byte)(value >> 8);
        destination[offset + 3] = (byte)value;
    }

    private static byte[] CreateImage(int width, int height, string format)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Navy);
            graphics.FillRectangle(Brushes.Orange, 0, 0, Math.Max(1, width / 2), Math.Max(1, height / 2));
        }
        using var output = new MemoryStream();
        bitmap.Save(output, format == "jpeg" ? ImageFormat.Jpeg : ImageFormat.Png);
        return output.ToArray();
    }

    private static void AssertPng(byte[] bytes, int width, int height)
    {
        Assert.InRange(bytes.LongLength, 1, MaxPngBytes);
        Assert.Equal(PngSignature, bytes.Take(PngSignature.Length).ToArray());
        using var input = new MemoryStream(bytes, writable: false);
        using var bitmap = new Bitmap(input);
        Assert.Equal(width, bitmap.Width);
        Assert.Equal(height, bitmap.Height);
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream input)
    {
        using var output = new MemoryStream();
        await input.CopyToAsync(output);
        return output.ToArray();
    }

    private static void MakeOversizedPng(string path)
    {
        Assert.Equal(PngSignature, File.ReadAllBytes(path).Take(PngSignature.Length).ToArray());
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.SetLength(MaxPngBytes + 1);
    }

    private sealed record PreparedAsset(
        string AssetId, int Width, int Height, int Blur, string Path);

    private sealed class PauseSecondPostContext : SynchronizationContext, IDisposable
    {
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _resume = new(false);
        private int _postCount;

        public Task Paused => _paused.Task;

        public int PostCount => Volatile.Read(ref _postCount);

        public void Resume() => _resume.Set();

        public override void Post(SendOrPostCallback callback, object? state)
        {
            if (Interlocked.Increment(ref _postCount) == 2)
            {
                _paused.TrySetResult();
                _resume.Wait();
            }
            callback(state);
        }

        public void Dispose()
        {
            Resume();
            _resume.Dispose();
        }
    }

    private sealed class WallpaperStoreFixture : IDisposable
    {
        private IWallpaperStore? _store;

        public WallpaperStoreFixture()
        {
            string id = Guid.NewGuid().ToString("N");
            SandboxRoot = Path.Combine(Path.GetTempPath(), $"retran-wallpaper-{id}");
            Root = Path.Combine(SandboxRoot, "store");
            OutsideRoot = Path.Combine(SandboxRoot, "external");
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(OutsideRoot);
        }

        public string SandboxRoot { get; }
        public string Root { get; }
        public string OutsideRoot { get; }
        public string RootWithSeparator => Path.EndsInDirectorySeparator(Root) ? Root : Root + Path.DirectorySeparatorChar;
        public IWallpaperStore Store => _store ??= CreateStore(Root);

        public void RestartStore() => _store = CreateStore(Root);

        public async Task<PreparedAsset> PrepareAsync(string assetId, int blur)
        {
            MethodInfo method = Store.GetType().GetMethod(
                "PrepareAsync",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                types: [typeof(string), typeof(int), typeof(CancellationToken)],
                modifiers: null) ?? throw new MissingMethodException(Store.GetType().FullName, "PrepareAsync");
            object taskObject;
            try
            {
                taskObject = method.Invoke(Store, [assetId, blur, CancellationToken.None])
                    ?? throw new InvalidOperationException("PrepareAsync returned null.");
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
            Task task = Assert.IsAssignableFrom<Task>(taskObject);
            await task;
            object result = taskObject.GetType().GetProperty("Result")?.GetValue(taskObject)
                ?? throw new InvalidOperationException("PrepareAsync returned no asset.");
            string path = (string)(result.GetType().GetProperty("Path")?.GetValue(result)
                ?? throw new InvalidOperationException("Prepared asset has no path."));
            Assert.StartsWith(RootWithSeparator, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
            return new PreparedAsset(
                (string)(result.GetType().GetProperty("AssetId")?.GetValue(result)
                    ?? throw new InvalidOperationException("Prepared asset has no id.")),
                (int)(result.GetType().GetProperty("Width")?.GetValue(result)
                    ?? throw new InvalidOperationException("Prepared asset has no width.")),
                (int)(result.GetType().GetProperty("Height")?.GetValue(result)
                    ?? throw new InvalidOperationException("Prepared asset has no height.")),
                (int)(result.GetType().GetProperty("Blur")?.GetValue(result)
                    ?? throw new InvalidOperationException("Prepared asset has no blur.")),
                path);
        }

        public string FindSourcePath(string assetId, params string[] preparedPaths)
        {
            var excluded = new HashSet<string>(preparedPaths.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
            string[] candidates = Directory.EnumerateFiles(Root, "*.png", SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(path).Contains(assetId, StringComparison.OrdinalIgnoreCase))
                .Where(path => !excluded.Contains(Path.GetFullPath(path)))
                .ToArray();
            return Assert.Single(candidates);
        }

        public string[] PreparedPngFiles(string assetId, string sourcePath) =>
            Directory.EnumerateFiles(Root, "*.png", SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(path).Contains(assetId, StringComparison.OrdinalIgnoreCase))
                .Where(path => !string.Equals(Path.GetFullPath(path), Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase))
                .ToArray();

        public string[] AllFiles() => Directory.Exists(Root)
            ? Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
                .Select(RelativePath).Order().ToArray()
            : [];

        public Dictionary<string, byte[]> SnapshotFiles() =>
            Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
                .ToDictionary(RelativePath, File.ReadAllBytes);

        public string RelativePath(string path) => Path.GetRelativePath(Root, path);

        public void Dispose()
        {
            if (_store is IDisposable disposable) disposable.Dispose();
            else if (_store is IAsyncDisposable asyncDisposable)
                asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(SandboxRoot)) Directory.Delete(SandboxRoot, recursive: true);
        }

        private static IWallpaperStore CreateStore(string root)
        {
            Type storeType = typeof(MauiProgram).Assembly.GetType(
                "ReTran_App.Services.Appearance.AppWallpaperStore", throwOnError: false)
                ?? throw new MissingMemberException(
                    "ReTran_App.Services.Appearance.AppWallpaperStore is not implemented.");
            ConstructorInfo constructor = storeType.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                types: [typeof(string)],
                modifiers: null)
                ?? throw new MissingMethodException(storeType.FullName, ".ctor(string rootPath)");
            return Assert.IsAssignableFrom<IWallpaperStore>(constructor.Invoke([root]));
        }
    }
}
