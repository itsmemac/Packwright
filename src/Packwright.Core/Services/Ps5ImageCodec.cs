using System.Runtime.InteropServices;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using Packwright.Core.Models;
using SkiaSharp;

namespace Packwright.Core.Services;

public static class Ps5ImageCodec
{
    public static byte[] DecodeDdsToPng(Stream ddsStream)
    {
        (byte[] rgba, int width, int height) = DecodeDdsToRgba(ddsStream);
        return EncodePng(rgba, width, height);
    }

    /// <summary>
    /// Decodes a DDS/BC texture to raw RGBA pixels. The UI builds a bitmap straight from these bytes,
    /// avoiding the intermediate PNG encode/decode a re-encoded PNG would require.
    /// </summary>
    public static (byte[] Rgba, int Width, int Height) DecodeDdsToRgba(Stream ddsStream)
    {
        ArgumentNullException.ThrowIfNull(ddsStream);
        if (!ddsStream.CanRead) throw new ArgumentException("The DDS stream must be readable.", nameof(ddsStream));
        var pixels = new BcDecoder().Decode2D(ddsStream);
        var colors = new ColorRgba32[checked(pixels.Width * pixels.Height)];
        pixels.Span.CopyTo(colors);
        return (MemoryMarshal.AsBytes(colors.AsSpan()).ToArray(), pixels.Width, pixels.Height);
    }

    /// <summary>
    /// Decodes a PNG and resizes it to <paramref name="width"/> x <paramref name="height"/> raw RGBA.
    /// Used to pre-build small grid thumbnails (for example trophy icons) on the background thread so
    /// the UI only has to blit the pixels. Returns null when the bytes are not a decodable image.
    /// </summary>
    public static Ps5ImageData? DecodePngToRgba(byte[] pngBytes, int width, int height)
    {
        if (pngBytes is null || pngBytes.Length == 0 || width <= 0 || height <= 0) return null;
        using SKBitmap? source = Decode(pngBytes, SKAlphaType.Unpremul);
        if (source is null) return null;
        if (source.Width == width && source.Height == height) return Ps5ImageData.FromRgba(ReadRgba(source), width, height);
        return Resize(source, width, height) is { } resized ? Ps5ImageData.FromRgba(resized, width, height) : null;
    }

    /// <summary>Resizes straight-alpha RGBA pixels. Returns null when that is not possible.</summary>
    public static byte[]? ResizeRgba(byte[] rgba, int width, int height, int newWidth, int newHeight)
    {
        if (width == newWidth && height == newHeight) return rgba;
        using var source = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        CopyRows(rgba, width * 4, source.GetPixels(), source.RowBytes, height);
        return Resize(source, newWidth, newHeight);
    }

    private static byte[]? Resize(SKBitmap source, int width, int height)
    {
        // Resized with premultiplied alpha so transparent edges do not bleed their hidden colour.
        var premultipliedInfo = new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using SKBitmap premultiplied = new(premultipliedInfo);
        using (SKPixmap pixels = source.PeekPixels())
            if (!pixels.ReadPixels(premultipliedInfo, premultiplied.GetPixels(), premultiplied.RowBytes, 0, 0)) return null;
        using SKBitmap? resized = premultiplied.Resize(
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), SKFilterQuality.High);
        if (resized is null || resized.Width != width || resized.Height != height) return null;
        return ReadRgba(resized);
    }

    /// <summary>Decodes a picture (PNG, JPEG, WebP, ...) to straight-alpha RGBA.</summary>
    /// <exception cref="InvalidDataException">The bytes are not a picture Packwright can read.</exception>
    public static (byte[] Rgba, int Width, int Height) DecodeToRgba(byte[] imageBytes)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        using SKBitmap bitmap = Decode(imageBytes, SKAlphaType.Unpremul)
            ?? throw new InvalidDataException("This is not a picture Packwright can read.");
        return (ReadRgba(bitmap), bitmap.Width, bitmap.Height);
    }

    /// <summary>Encodes RGBA pixels as a 24-bit PNG without transparency. What is see-through is laid over black.</summary>
    public static byte[] EncodeOpaquePng(byte[] rgba, int width, int height)
    {
        if (rgba.Length < checked(width * height * 4)) throw new ArgumentException("The pixel buffer is too small.", nameof(rgba));
        byte[] flat = new byte[width * height * 4];
        for (int i = 0; i < flat.Length; i += 4)
        {
            int alpha = rgba[i + 3];
            for (int c = 0; c < 3; c++) flat[i + c] = (byte)((rgba[i + c] * alpha + 127) / 255);
            flat[i + 3] = 255;
        }
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        CopyRows(flat, width * 4, bitmap.GetPixels(), bitmap.RowBytes, height);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("The picture could not be saved as PNG.");
        return data.ToArray();
    }

    /// <summary>Encodes straight-alpha RGBA pixels as a PNG.</summary>
    public static byte[] EncodePng(byte[] rgba, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Invalid image size.");
        if (rgba.Length < checked(width * height * 4)) throw new ArgumentException("The pixel buffer is too small.", nameof(rgba));
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        CopyRows(rgba, width * 4, bitmap.GetPixels(), bitmap.RowBytes, height);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("The picture could not be saved as PNG.");
        return data.ToArray();
    }

    private static SKBitmap? Decode(byte[] bytes, SKAlphaType alphaType)
    {
        using var data = SKData.CreateCopy(bytes);
        using SKCodec? codec = SKCodec.Create(data);
        if (codec is null) return null;
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, alphaType);
        if (info.Width <= 0 || info.Height <= 0) return null;
        var bitmap = new SKBitmap(info);
        SKCodecResult result = codec.GetPixels(info, bitmap.GetPixels());
        if (result is SKCodecResult.Success or SKCodecResult.IncompleteInput) return bitmap;
        bitmap.Dispose();
        return null;
    }

    // Straight-alpha RGBA rows without padding, whatever the bitmap's own alpha type and row length.
    private static byte[] ReadRgba(SKBitmap bitmap)
    {
        int width = bitmap.Width, height = bitmap.Height;
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        byte[] rgba = new byte[checked(width * height * 4)];
        GCHandle pin = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            using SKPixmap pixmap = bitmap.PeekPixels();
            if (!pixmap.ReadPixels(info, pin.AddrOfPinnedObject(), width * 4, 0, 0))
                throw new InvalidDataException("The picture's pixels could not be read.");
        }
        finally { pin.Free(); }
        return rgba;
    }

    private static void CopyRows(byte[] rgba, int rowLength, nint pixels, int rowBytes, int height)
    {
        for (int y = 0; y < height; y++) Marshal.Copy(rgba, y * rowLength, pixels + y * rowBytes, rowLength);
    }
}
