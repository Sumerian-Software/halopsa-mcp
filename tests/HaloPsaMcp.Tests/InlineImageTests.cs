using HaloPsaMcp.Modules.HaloPsa.Typed;
using SkiaSharp;
using Xunit;

namespace HaloPsaMcp.Tests;

public class InlineImageTests {
    internal static byte[] Picture(int width, int height, SKEncodedImageFormat format, bool noise = false) {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(SKColors.SteelBlue);
        if (noise) {
            var state = 1u;
            for (var y = 0; y < height; y++) {
                for (var x = 0; x < width; x++) {
                    state = (state * 1664525u) + 1013904223u;
                    bitmap.SetPixel(x, y, new SKColor((byte)(state >> 24), (byte)(state >> 16), (byte)(state >> 8)));
                }
            }
        }
        using var data = bitmap.Encode(format, 95);
        return data.ToArray();
    }

    [Fact]
    public async Task An_image_that_fits_is_returned_unchanged_with_its_real_type() {
        var jpeg = Picture(100, 50, SKEncodedImageFormat.Jpeg);

        var shown = await InlineImage.PrepareAsync(jpeg, "image/png", 100_000, CancellationToken.None);

        Assert.Same(jpeg, shown!.Content);
        Assert.Equal("image/jpeg", shown.ContentType);
        Assert.Null(shown.ConvertedFrom);
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    public async Task An_image_over_the_limit_is_scaled_down_and_keeps_its_shape(SKEncodedImageFormat format) {
        var large = Picture(1200, 600, format, noise: true);
        const int limit = 100_000;
        Assert.True(large.Length > limit);

        var shown = await InlineImage.PrepareAsync(large, "image/png", limit, CancellationToken.None);

        Assert.InRange(shown!.Content.Length, 1, limit);
        Assert.Equal("image/jpeg", shown.ContentType);
        Assert.InRange((double)shown.Width / shown.Height, 1.98, 2.02);
        Assert.Contains("1200x600", shown.ConvertedFrom, StringComparison.Ordinal);
        using var decoded = SKBitmap.Decode(shown.Content);
        Assert.Equal(shown.Width, decoded.Width);
    }

    [Fact]
    public async Task An_image_with_an_edge_that_is_too_long_is_scaled_down_even_when_small() {
        var shown = await InlineImage.PrepareAsync(Picture(9000, 100, SKEncodedImageFormat.Png), "image/png", 1_000_000, CancellationToken.None);

        Assert.Equal("image/png", shown!.ContentType);
        Assert.Equal(2000, shown.Width);
    }

    [Fact]
    public async Task A_bitmap_is_converted_to_png() {
        byte[] bmp = [
            0x42, 0x4D, 0x3A, 0, 0, 0, 0, 0, 0, 0, 0x36, 0, 0, 0, 0x28, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0x18, 0,
            0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0
        ];

        var shown = await InlineImage.PrepareAsync(bmp, "image/bmp", 1_000_000, CancellationToken.None);

        Assert.Equal("image/png", shown!.ContentType);
        using var decoded = SKBitmap.Decode(shown.Content);
        Assert.Equal(new SKColor(255, 0, 0), decoded.GetPixel(0, 0));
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
    public async Task Photos_are_turned_upright(int orientation, string corners) {
        var photo = WithOrientation(Quadrants(9000, 200), orientation);

        var shown = await InlineImage.PrepareAsync(photo, "image/jpeg", 1_000_000, CancellationToken.None);

        using var image = SKBitmap.Decode(shown!.Content);
        Assert.Equal(orientation >= 5, image.Height > image.Width);
        Assert.Equal(corners, string.Concat(
            Name(image.GetPixel(image.Width / 4, image.Height / 4)), Name(image.GetPixel(image.Width * 3 / 4, image.Height / 4)),
            Name(image.GetPixel(image.Width / 4, image.Height * 3 / 4)), Name(image.GetPixel(image.Width * 3 / 4, image.Height * 3 / 4))));
    }

    [Fact]
    public async Task Unreadable_or_oversized_images_are_not_shown() {
        Assert.Null(await InlineImage.PrepareAsync(new byte[2048], "image/png", 1024, CancellationToken.None));
        Assert.Null(await InlineImage.PrepareAsync(new byte[10], "image/heic", 1024, CancellationToken.None));
        Assert.Null(await InlineImage.PrepareAsync(
            Picture(8001, 5000, SKEncodedImageFormat.Png), "image/png", 10_000_000, CancellationToken.None));
    }

    private static byte[] Quadrants(int width, int height) {
        using var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint();
        SKColor[] colors = [SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.Yellow];
        for (var i = 0; i < colors.Length; i++) {
            paint.Color = colors[i];
            canvas.DrawRect(i % 2 * width / 2f, i / 2 * height / 2f, width / 2f, height / 2f, paint);
        }
        canvas.Flush();
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95);
        return data.ToArray();
    }

    private static byte[] WithOrientation(byte[] jpeg, int orientation) {
        byte[] exif = [
            0xFF, 0xE1, 0, 34, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0, 0, 0, 0, 0
        ];
        return [.. jpeg[..2], .. exif, .. jpeg[2..]];
    }

    private static char Name(SKColor color) =>
        (color.Red > 128, color.Green > 128) switch {
            (true, true) => 'Y',
            (true, false) => 'R',
            (false, true) => 'G',
            _ => 'B'
        };
}
