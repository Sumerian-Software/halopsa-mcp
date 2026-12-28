using SkiaSharp;

namespace HaloPsaMcp.Modules.HaloPsa.Typed;

internal sealed record PreparedImage(byte[] Content, string ContentType, int Width = 0, int Height = 0, string? ConvertedFrom = null);

/// <summary>Makes an image fit for an MCP image block: a type and size Claude accepts, within the inline limit.</summary>
internal static class InlineImage {
    // https://docs.claude.com/en/docs/build-with-claude/vision
    private static readonly HashSet<string> ShownTypes = new(StringComparer.OrdinalIgnoreCase) {
        "image/png", "image/jpeg", "image/gif", "image/webp"
    };
    private const int MaxShownEdge = 8000;

    private const int ScaledEdge = 2000;
    private const int MinScaledEdge = 200;
    private const int JpegQuality = 85;
    private const int PngQuality = 100;
    private const long MaxPixels = 50_000_000;
    private const long MaxDecodedPixels = 25_000_000;
    private static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    // One at a time: a decoded image can take 100 MB.
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>The image as it is when it fits, otherwise converted and scaled down; null when neither works.</summary>
    internal static async Task<PreparedImage?> PrepareAsync(byte[] content, string type, long maxBytes, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(content);
        var fits = content.LongLength <= maxBytes;
        using var stream = new SKMemoryStream(content);
        using var codec = SKCodec.Create(stream, out var opened);
        if (opened != SKCodecResult.Success) {
            return fits && ShownTypes.Contains(type) ? new PreparedImage(content, type) : null;
        }
        var size = codec.Info.Size;
        var actualType = MediaType(codec.EncodedFormat) ?? type;
        if (fits && ShownTypes.Contains(actualType) && Math.Max(size.Width, size.Height) <= MaxShownEdge) {
            return new PreparedImage(content, actualType, size.Width, size.Height);
        }
        if ((long)size.Width * size.Height > MaxPixels) {
            return null;
        }

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            return Convert(codec, $"{actualType}, {size.Width}x{size.Height}, {content.Length} bytes", maxBytes, cancellationToken);
        } finally {
            Gate.Release();
        }
    }

    private static PreparedImage? Convert(SKCodec codec, string original, long maxBytes, CancellationToken cancellationToken) {
        using var decoded = Decode(codec);
        if (decoded is null) {
            return null;
        }
        var edge = Math.Min(ScaledEdge, Math.Max(decoded.Width, decoded.Height));
        if (codec.EncodedFormat != SKEncodedImageFormat.Jpeg) {
            using var lossless = Render(decoded, codec.EncodedOrigin, edge, SKColors.Transparent);
            if (Encode(lossless, SKEncodedImageFormat.Png, PngQuality) is { } png && png.LongLength <= maxBytes) {
                return new PreparedImage(png, "image/png", lossless.Width, lossless.Height, original);
            }
        }
        for (; edge >= MinScaledEdge; edge = edge * 3 / 4) {
            cancellationToken.ThrowIfCancellationRequested();
            using var scaled = Render(decoded, codec.EncodedOrigin, edge, SKColors.White);
            if (Encode(scaled, SKEncodedImageFormat.Jpeg, JpegQuality) is { } jpeg && jpeg.LongLength <= maxBytes) {
                return new PreparedImage(jpeg, "image/jpeg", scaled.Width, scaled.Height, original);
            }
        }
        return null;
    }

    private static SKBitmap? Decode(SKCodec codec) {
        var full = codec.Info.Size;
        var scale = Math.Min(1f, (float)ScaledEdge / Math.Max(full.Width, full.Height));
        var size = codec.GetScaledDimensions(scale);
        if ((long)size.Width * size.Height > MaxDecodedPixels) {
            return null;
        }
        var bitmap = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) is SKCodecResult.Success or SKCodecResult.IncompleteInput) {
            // SKImage.FromBitmap copies the pixels of a mutable bitmap.
            bitmap.SetImmutable();
            return bitmap;
        }
        bitmap.Dispose();
        return null;
    }

    private static SKBitmap Render(SKBitmap source, SKEncodedOrigin origin, int edge, SKColor background) {
        var scale = Math.Min(1f, (float)edge / Math.Max(source.Width, source.Height));
        var width = Math.Max(1, (int)MathF.Round(source.Width * scale));
        var height = Math.Max(1, (int)MathF.Round(source.Height * scale));
        var sideways = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var target = new SKBitmap(new SKImageInfo(sideways ? height : width, sideways ? width : height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(target);
        using var image = SKImage.FromBitmap(source);
        canvas.Clear(background);
        canvas.Concat(Upright(origin, width, height));
        canvas.DrawImage(image, new SKRect(0, 0, width, height), Sampling);
        return target;
    }

    // EXIF orientation: x' = scaleX*x + skewX*y + transX, y' = skewY*x + scaleY*y + transY.
    private static SKMatrix Upright(SKEncodedOrigin origin, float width, float height) => origin switch {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, height, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, height, -1, 0, width, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, width, 0, 0, 1),
        _ => SKMatrix.Identity
    };

    private static byte[]? Encode(SKBitmap bitmap, SKEncodedImageFormat format, int quality) {
        using var encoded = bitmap.Encode(format, quality);
        return encoded?.ToArray();
    }

    private static string? MediaType(SKEncodedImageFormat format) => format switch {
        SKEncodedImageFormat.Png => "image/png",
        SKEncodedImageFormat.Jpeg => "image/jpeg",
        SKEncodedImageFormat.Gif => "image/gif",
        SKEncodedImageFormat.Webp => "image/webp",
        SKEncodedImageFormat.Bmp => "image/bmp",
        SKEncodedImageFormat.Ico => "image/x-icon",
        _ => null
    };
}
