using System.Buffers.Binary;
using System.Text;
using SkiaSharp;
using TrustRent.Shared.Services;

namespace TrustRent.Tests.Shared;

public class ImageOptimizerTests
{
    private static byte[] Photo(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Red);
        using var paint = new SKPaint();
        paint.Color = SKColors.Lime;
        canvas.DrawRect(width / 2, 0, width, height / 2, paint);
        paint.Color = SKColors.Blue;
        canvas.DrawRect(0, height / 2, width / 2, height, paint);
        paint.Color = SKColors.Yellow;
        canvas.DrawRect(width / 2, height / 2, width, height, paint);
        using var data = bitmap.Encode(format, 95);
        return data.ToArray();
    }

    [Theory]
    [InlineData(800, 600, 1920, 800, 600, SKEncodedImageFormat.Png)]
    [InlineData(3000, 2000, 1920, 1920, 1280, SKEncodedImageFormat.Jpeg)]
    [InlineData(2000, 1500, 1024, 1024, 768, SKEncodedImageFormat.Webp)]
    [InlineData(3840, 2160, 1920, 1920, 1080, SKEncodedImageFormat.Png)]
    [InlineData(700, 2100, 1920, 700, 2100, SKEncodedImageFormat.Jpeg)]
    public async Task ResizesWithoutUpscalingAndReturnsReadableWebp(int width, int height, int limit,
        int expectedWidth, int expectedHeight, SKEncodedImageFormat format)
    {
        var bytes = Photo(width, height, format);
        using var header = new MemoryStream(bytes);
        ImageOptimizer.ValidateHeader(header);
        using var input = new MemoryStream(bytes);
        using var output = await ImageOptimizer.OptimizeAsync(input, limit);
        Assert.True(input.CanRead);
        Assert.Equal(0, output.Position);
        using var codec = SKCodec.Create(output);
        Assert.Equal(SKEncodedImageFormat.Webp, codec.EncodedFormat);
        Assert.Equal(expectedWidth, codec.Info.Width);
        Assert.Equal(expectedHeight, codec.Info.Height);
        using var decoded = SKBitmap.Decode(codec);
        Assert.NotNull(decoded);
    }

    // APP1 with a little-endian TIFF orientation tag and a synthetic GPS version tag.
    private static Stream OrientedPhoto(byte orientation)
    {
        var jpeg = Photo(160, 80, SKEncodedImageFormat.Jpeg);
        byte[] exif = [
            0xff, 0xe1, 0, 64, 69, 120, 105, 102, 0, 0,
            73, 73, 42, 0, 8, 0, 0, 0,
            2, 0,
            0x12, 1, 3, 0, 1, 0, 0, 0, orientation, 0, 0, 0,
            0x25, 0x88, 4, 0, 1, 0, 0, 0, 38, 0, 0, 0,
            0, 0, 0, 0,
            1, 0, 0, 0, 1, 0, 4, 0, 0, 0, 2, 3, 0, 0, 0, 0, 0, 0
        ];
        return new MemoryStream([.. jpeg[..2], .. exif, .. jpeg[2..]]);
    }

    [Theory]
    [InlineData(1, "RGBY")]
    [InlineData(2, "GRYB")]
    [InlineData(3, "YBGR")]
    [InlineData(4, "BYRG")]
    [InlineData(5, "RBGY")]
    [InlineData(6, "BRYG")]
    [InlineData(7, "YGBR")]
    [InlineData(8, "GYRB")]
    public async Task AppliesOrientationBeforeWidthLimitAndDropsExif(byte orientation, string corners)
    {
        using var input = OrientedPhoto(orientation);
        using var output = await ImageOptimizer.OptimizeAsync(input, 64);
        using var bytes = new MemoryStream();
        await output.CopyToAsync(bytes);
        var webp = bytes.ToArray();
        Assert.DoesNotContain("EXIF", Encoding.ASCII.GetString(webp));
        using var image = SKBitmap.Decode(webp);
        Assert.Equal(64, image.Width);
        Assert.Equal(orientation < 5 ? 32 : 128, image.Height);
        var x = image.Width / 4;
        var y = image.Height / 4;
        static char Colour(SKColor pixel) => pixel.Red > 180 && pixel.Green > 180 ? 'Y'
            : pixel.Red > 180 ? 'R' : pixel.Green > 180 ? 'G' : pixel.Blue > 180 ? 'B' : '?';
        Assert.Equal(corners, new string([
            Colour(image.GetPixel(x, y)), Colour(image.GetPixel(3 * x, y)),
            Colour(image.GetPixel(x, 3 * y)), Colour(image.GetPixel(3 * x, 3 * y))
        ]));
    }

    [Fact]
    public async Task PreservesTransparency()
    {
        using var bitmap = new SKBitmap(32, 32);
        bitmap.Erase(SKColors.Transparent);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var input = png.AsStream();
        using var output = await ImageOptimizer.OptimizeAsync(input);
        using var decoded = SKBitmap.Decode(output);
        Assert.Equal(0, decoded.GetPixel(10, 10).Alpha);
    }

    [Fact]
    public async Task AcceptsTicketGif()
    {
        using var input = new MemoryStream(Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=="));
        using var output = await ImageOptimizer.OptimizeAsync(input);
        using var decoded = SKBitmap.Decode(output);
        Assert.Equal(1, decoded.Width);
    }

    [Theory]
    [InlineData(12001, 10)]
    [InlineData(8000, 7000)]
    public async Task RejectsExcessiveDimensionsBeforeDecoding(ushort width, ushort height)
    {
        var jpeg = Photo(16, 16, SKEncodedImageFormat.Jpeg);
        var frame = jpeg.AsSpan().IndexOf(new byte[] { 0xff, 0xc0 });
        Assert.True(frame >= 0);
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(frame + 5), height);
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(frame + 7), width);
        using var header = new MemoryStream(jpeg);
        Assert.Contains("megapíxeis", Assert.Throws<InvalidDataException>(() => ImageOptimizer.ValidateHeader(header)).Message);
        using var input = new MemoryStream(jpeg);
        await Assert.ThrowsAsync<InvalidDataException>(() => ImageOptimizer.OptimizeAsync(input));
    }

    [Fact]
    public async Task RejectsOversizeCorruptAndIncompleteFiles()
    {
        using var large = new MemoryStream(new byte[20 * 1024 * 1024 + 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ImageOptimizer.OptimizeAsync(large));
        Assert.Equal(0, large.Position);
        var jpeg = Photo(512, 512, SKEncodedImageFormat.Jpeg);
        foreach (var bytes in new[] { Array.Empty<byte>(), "invalid"u8.ToArray(), jpeg[..(jpeg.Length / 2)] })
        {
            using var input = new MemoryStream(bytes);
            await Assert.ThrowsAsync<InvalidDataException>(() => ImageOptimizer.OptimizeAsync(input));
        }
    }
}
