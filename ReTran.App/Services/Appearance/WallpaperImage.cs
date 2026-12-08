using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Image = System.Drawing.Image;
using ImageFormat = System.Drawing.Imaging.ImageFormat;

namespace ReTran_App.Services.Appearance;

/// <summary>
/// Validates, normalizes and preprocesses wallpaper images outside capture and render frame loops.
/// Kiểm tra, chuẩn hóa và tiền xử lý ảnh wallpaper bên ngoài frame loop capture và render.
/// </summary>
internal static class WallpaperImage
{
    internal const int MaxInputBytes = 10 * 1024 * 1024;
    internal const long MaxPngBytes = 64L * 1024 * 1024;
    internal const int MaxDimension = 4096;

    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>
    /// Copies at most 10 MiB from a caller stream into an App-owned temporary file.
    /// Chép tối đa 10 MiB từ stream của caller vào file tạm do App sở hữu.
    /// </summary>
    internal static async Task CopyInputAsync(
        Stream input,
        string temporaryPath,
        CancellationToken cancellationToken)
    {
        await using var output = new FileStream(
            temporaryPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            int read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            total += read;
            if (total > MaxInputBytes)
                throw new InvalidDataException("The wallpaper input exceeds the 10 MiB limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        await output.FlushAsync(cancellationToken);
        output.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Validates a PNG/JPEG temporary input and writes a normalized PNG temporary file.
    /// Kiểm tra input tạm PNG/JPEG và ghi một file PNG tạm đã chuẩn hóa.
    /// </summary>
    internal static WallpaperImageInfo Normalize(
        string inputPath,
        string outputPath,
        CancellationToken cancellationToken)
    {
        using var input = OpenImageRead(inputPath);
        ValidateSignature(input, pngOnly: false);
        using Image image = Decode(input);
        ValidateDimensions(image, new FileInfo(inputPath).Length);
        cancellationToken.ThrowIfCancellationRequested();
        SavePng(image, outputPath, cancellationToken);
        return ValidatePng(outputPath, cancellationToken);
    }

    /// <summary>
    /// Validates a normalized source and writes one bounded prepared blur variant.
    /// Kiểm tra source đã chuẩn hóa và ghi một prepared blur variant trong giới hạn.
    /// </summary>
    internal static WallpaperImageInfo Prepare(
        string sourcePath,
        string outputPath,
        int blur,
        CancellationToken cancellationToken)
    {
        using var input = OpenImageRead(sourcePath);
        ValidateSignature(input, pngOnly: true);
        using Image image = Decode(input);
        WallpaperImageInfo info = ValidateDimensions(image, new FileInfo(sourcePath).Length);
        EnsurePngLength(info.LengthBytes);
        cancellationToken.ThrowIfCancellationRequested();

        if (blur == 0)
        {
            SavePng(image, outputPath, cancellationToken);
        }
        else
        {
            using Bitmap blurred = CreateBlurred(image, blur, cancellationToken);
            SavePng(blurred, outputPath, cancellationToken);
        }

        WallpaperImageInfo prepared = ValidatePng(outputPath, cancellationToken);
        return prepared.Width == info.Width && prepared.Height == info.Height
            ? prepared
            : throw new InvalidDataException("The prepared wallpaper dimensions changed unexpectedly.");
    }

    /// <summary>
    /// Validates persisted PNG length, signature, decoding and dimensions before it can be served.
    /// Kiểm tra độ dài, signature, decode và kích thước của PNG đã lưu trước khi phục vụ.
    /// </summary>
    internal static WallpaperImageInfo ValidatePng(
        string path,
        CancellationToken cancellationToken)
    {
        long length = new FileInfo(path).Length;
        EnsurePngLength(length);
        cancellationToken.ThrowIfCancellationRequested();
        using var input = OpenImageRead(path);
        ValidateSignature(input, pngOnly: true);
        using Image image = Decode(input);
        return ValidateDimensions(image, length);
    }

    private static FileStream OpenImageRead(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.Read | FileShare.Delete,
        81920,
        FileOptions.SequentialScan);

    private static Image Decode(Stream input)
    {
        try
        {
            return Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: true);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or OutOfMemoryException)
        {
            throw new InvalidDataException("The wallpaper image cannot be decoded.", ex);
        }
    }

    private static WallpaperImageInfo ValidateDimensions(Image image, long length)
    {
        if (image.Width is < 1 or > MaxDimension || image.Height is < 1 or > MaxDimension)
            throw new InvalidDataException("The wallpaper dimensions must be between 1 and 4096 pixels.");
        return new WallpaperImageInfo(image.Width, image.Height, length);
    }

    private static void EnsurePngLength(long length)
    {
        if (length is < 1 or > MaxPngBytes)
            throw new InvalidDataException("The wallpaper PNG exceeds the 64 MiB limit or is empty.");
    }

    private static void ValidateSignature(Stream input, bool pngOnly)
    {
        Span<byte> header = stackalloc byte[PngSignature.Length];
        int total = 0;
        while (total < header.Length)
        {
            int read = input.Read(header[total..]);
            if (read == 0) break;
            total += read;
        }
        input.Position = 0;

        bool isPng = total == PngSignature.Length && header.SequenceEqual(PngSignature);
        bool isJpeg = total >= 3 && header[0] == 0xff && header[1] == 0xd8 && header[2] == 0xff;
        if (!isPng && (pngOnly || !isJpeg))
            throw new InvalidDataException(pngOnly
                ? "The persisted wallpaper is not a PNG."
                : "The wallpaper input must have a PNG or JPEG signature.");
    }

    private static void SavePng(Image image, string outputPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using (var output = new FileStream(
            outputPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81920,
            FileOptions.SequentialScan))
        {
            image.Save(output, ImageFormat.Png);
            output.Flush(flushToDisk: true);
            EnsurePngLength(output.Length);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static Bitmap CreateBlurred(Image image, int blur, CancellationToken cancellationToken)
    {
        var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppPArgb);
        try
        {
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.CompositingQuality = CompositingQuality.HighQuality;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(
                    image,
                    new Rectangle(0, 0, image.Width, image.Height),
                    0,
                    0,
                    image.Width,
                    image.Height,
                    GraphicsUnit.Pixel);
            }
            ApplyBoxBlur(bitmap, blur, cancellationToken);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static void ApplyBoxBlur(Bitmap bitmap, int radius, CancellationToken cancellationToken)
    {
        var bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        BitmapData data = bitmap.LockBits(bounds, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
        try
        {
            if (data.Stride <= 0)
                throw new InvalidDataException("The wallpaper bitmap has an unsupported layout.");
            int stride = data.Stride;
            int length = checked(stride * bitmap.Height);
            byte[] pixels = new byte[length];
            Marshal.Copy(data.Scan0, pixels, 0, length);
            byte[] scratch = new byte[length];

            // PArgb channels are already alpha-weighted, so independent horizontal/vertical
            // box passes do not bleed RGB from transparent pixels into visible wallpaper edges.
            // Các kênh PArgb đã được trọng số alpha, nên hai pass box ngang/dọc độc lập không
            // kéo RGB từ pixel trong suốt vào mép wallpaper đang hiển thị.
            BoxBlurHorizontal(pixels, scratch, bitmap.Width, bitmap.Height, stride, radius, cancellationToken);
            BoxBlurVertical(scratch, pixels, bitmap.Width, bitmap.Height, stride, radius, cancellationToken);
            Marshal.Copy(pixels, 0, data.Scan0, length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static void BoxBlurHorizontal(
        byte[] input,
        byte[] output,
        int width,
        int height,
        int stride,
        int radius,
        CancellationToken cancellationToken)
    {
        int divisor = radius * 2 + 1;
        for (int y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int row = y * stride;
            Span<int> sums = stackalloc int[4];
            for (int offset = -radius; offset <= radius; offset++)
            {
                int index = row + Clamp(offset, 0, width - 1) * 4;
                for (int channel = 0; channel < 4; channel++) sums[channel] += input[index + channel];
            }

            for (int x = 0; x < width; x++)
            {
                int destination = row + x * 4;
                for (int channel = 0; channel < 4; channel++)
                    output[destination + channel] = (byte)(sums[channel] / divisor);
                if (x == width - 1) break;

                int remove = row + Clamp(x - radius, 0, width - 1) * 4;
                int add = row + Clamp(x + radius + 1, 0, width - 1) * 4;
                for (int channel = 0; channel < 4; channel++)
                    sums[channel] += input[add + channel] - input[remove + channel];
            }
        }
    }

    private static void BoxBlurVertical(
        byte[] input,
        byte[] output,
        int width,
        int height,
        int stride,
        int radius,
        CancellationToken cancellationToken)
    {
        int divisor = radius * 2 + 1;
        int columns = width * 4;
        int[] sums = new int[columns];
        for (int offset = -radius; offset <= radius; offset++)
        {
            int row = Clamp(offset, 0, height - 1) * stride;
            for (int column = 0; column < columns; column++) sums[column] += input[row + column];
        }

        for (int y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int destination = y * stride;
            for (int column = 0; column < columns; column++)
                output[destination + column] = (byte)(sums[column] / divisor);
            if (y == height - 1) break;

            int remove = Clamp(y - radius, 0, height - 1) * stride;
            int add = Clamp(y + radius + 1, 0, height - 1) * stride;
            for (int column = 0; column < columns; column++)
                sums[column] += input[add + column] - input[remove + column];
        }
    }

    private static int Clamp(int value, int minimum, int maximum) =>
        value < minimum ? minimum : value > maximum ? maximum : value;
}

/// <summary>
/// Describes decoded dimensions and persisted length for an intermediate wallpaper image.
/// Mô tả kích thước đã decode và độ dài đã lưu của một ảnh wallpaper trung gian.
/// </summary>
internal readonly record struct WallpaperImageInfo(int Width, int Height, long LengthBytes);
