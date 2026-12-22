using SkiaSharp;

namespace TrustRent.Shared.Services;

public static class ImageOptimizer
{
    private const int MaxBytes = 20 * 1024 * 1024;
    private const int MaxSide = 12_000;
    private const long MaxPixels = 50_000_000;
    private const int Quality = 80;
    private const string InvalidImage = "Não foi possível ler a imagem. Verifica o ficheiro e tenta novamente.";
    private const string TooLarge = "A imagem excede o limite de 20 MB.";
    private const string TooManyPixels = "Usa uma imagem até 50 megapíxeis e com até 12 000 píxeis de cada lado.";

    // Limit simultaneous native pixel buffers across background jobs and HTTP uploads.
    private static readonly SemaphoreSlim Processing = new(1, 1);

    // Check an independent, buffered upload stream before queuing property photos.
    // SKCodec owns this stream. The original form file can still be opened for storage.
    public static void ValidateHeader(Stream upload)
    {
        if (upload.Length > MaxBytes) throw new InvalidDataException(TooLarge);
        using var codec = SKCodec.Create(upload) ?? throw new InvalidDataException(InvalidImage);
        ValidateSize(codec.Info);
    }

    private static void ValidateSize(SKImageInfo info)
    {
        if (info.Width <= 0 || info.Height <= 0) throw new InvalidDataException(InvalidImage);
        if (info.Width > MaxSide || info.Height > MaxSide || (long)info.Width * info.Height > MaxPixels)
            throw new InvalidDataException(TooManyPixels);
    }

    public static async Task<Stream> OptimizeAsync(Stream inputStream, int maxWidth = 1920)
    {
        ArgumentNullException.ThrowIfNull(inputStream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWidth);
        await Processing.WaitAsync();
        try
        {
            using var buffer = await BufferAsync(inputStream);
            using var codec = SKCodec.Create(buffer) ?? throw new InvalidDataException(InvalidImage);
            ValidateSize(codec.Info);
            return Encode(codec, maxWidth);
        }
        finally
        {
            Processing.Release();
        }
    }

    private static async Task<MemoryStream> BufferAsync(Stream input)
    {
        var length = input.CanSeek ? input.Length - input.Position : 0;
        if (length > MaxBytes) throw new InvalidDataException(TooLarge);
        var buffer = new MemoryStream((int)length);
        var chunk = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > MaxBytes) throw new InvalidDataException(TooLarge);
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        return buffer;
    }

    private static Stream Encode(SKCodec codec, int maxWidth)
    {
        var origin = codec.EncodedOrigin;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var width = swap ? codec.Info.Height : codec.Info.Width;
        var height = swap ? codec.Info.Width : codec.Info.Height;
        var targetWidth = Math.Min(width, maxWidth);
        var targetHeight = Math.Max(1, (int)Math.Round((double)height * targetWidth / width));

        // Ask the decoder to reduce large photos before allocating a full-resolution bitmap.
        var size = codec.GetScaledDimensions((float)targetWidth / width);
        var sourceInfo = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        ValidateSize(sourceInfo);
        using var source = new SKBitmap(sourceInfo);
        if (codec.GetPixels(sourceInfo, source.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException(InvalidImage);

        // Render pixels only. EXIF, location and other source metadata are never copied.
        using var output = new SKBitmap(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(output))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.SetMatrix(Orientation(origin, targetWidth, targetHeight));
            var bounds = swap ? SKRect.Create(targetHeight, targetWidth) : SKRect.Create(targetWidth, targetHeight);
            canvas.DrawBitmap(source, bounds, new SKSamplingOptions(SKFilterMode.Linear));
        }

        var stream = new MemoryStream();
        if (!output.Encode(stream, SKEncodedImageFormat.Webp, Quality))
            throw new InvalidDataException("Não foi possível converter a imagem para WebP.");
        stream.Position = 0;
        return stream;
    }

    // Map the eight EXIF orientations to upright display coordinates, including mirrored photos.
    private static SKMatrix Orientation(SKEncodedOrigin origin, int w, int h) => origin switch
    {
        SKEncodedOrigin.TopRight => new(-1, 0, w, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new(-1, 0, w, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new(1, 0, 0, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new(0, -1, w, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new(0, -1, w, -1, 0, h, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new(0, 1, 0, -1, 0, h, 0, 0, 1),
        _ => SKMatrix.CreateIdentity()
    };
}
