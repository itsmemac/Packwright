using System.Buffers.Binary;

namespace Packwright.Core.Services;

/// <summary>
/// Prepares the files that give a title its look and sound on the console: the background pictures (sce_sys/pic0.png and
/// pic1.png) and the music of its home screen (sce_sys/snd0.at9).
/// </summary>
public static class Ps5TitleMedia
{
    public const int BackgroundWidth = 3840, BackgroundHeight = 2160, IconSize = 512;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    // The ATRAC9 sub-format id, 47E142D2-36BA-4D8D-88FC-61654F8C836C, as a WAVE header stores it.
    private static ReadOnlySpan<byte> Atrac9Id => [0xD2, 0x42, 0xE1, 0x47, 0xBA, 0x36, 0x8D, 0x4D, 0x88, 0xFC, 0x61, 0x65, 0x4F, 0x8C, 0x83, 0x6C];

    /// <summary>
    /// Turns a picture (PNG, JPEG, WebP, DDS, ...) into the 3840x2160 PNG a background has to be. It is scaled to fill the
    /// frame and what sticks out is cut off evenly. A PNG that is already right is returned as it is.
    /// </summary>
    /// <exception cref="InvalidDataException">The bytes are not a picture Packwright can read.</exception>
    public static byte[] BackgroundPng(byte[] picture) => TitlePng(picture, BackgroundWidth, BackgroundHeight);

    /// <summary>The same for the 512x512 PNG of an icon.</summary>
    /// <exception cref="InvalidDataException">The bytes are not a picture Packwright can read.</exception>
    public static byte[] IconPng(byte[] picture) => TitlePng(picture, IconSize, IconSize);

    // Real titles carry these pictures as 24-bit PNGs, without transparency, so what is see-through becomes black.
    private static byte[] TitlePng(byte[] picture, int frameWidth, int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (picture.AsSpan().StartsWith("DDS "u8))
        {
            try { picture = Ps5ImageCodec.DecodeDdsToPng(new MemoryStream(picture, writable: false)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { throw new InvalidDataException("This is not a texture Packwright can read.", ex); }
        }
        bool isPng = picture.AsSpan().StartsWith(PngSignature);
        (byte[] rgba, int width, int height) = Ps5ImageCodec.DecodeToRgba(picture);
        // Byte 24 of a PNG is its bit depth and byte 25 its colour type; 2 is RGB without alpha.
        if (isPng && picture[24] == 8 && picture[25] == 2 && width == frameWidth && height == frameHeight) return picture;

        // The largest part around the middle with the shape of the frame.
        int cropWidth = Math.Max(1, (int)Math.Min(width, (long)height * frameWidth / frameHeight));
        int cropHeight = Math.Max(1, (int)Math.Min(height, (long)width * frameHeight / frameWidth));
        if (cropWidth != width || cropHeight != height)
        {
            byte[] cropped = new byte[checked(cropWidth * cropHeight * 4)];
            int left = (width - cropWidth) / 2, top = (height - cropHeight) / 2;
            for (int y = 0; y < cropHeight; y++)
                rgba.AsSpan(((top + y) * width + left) * 4, cropWidth * 4).CopyTo(cropped.AsSpan(y * cropWidth * 4));
            rgba = cropped;
        }
        byte[] scaled = Ps5ImageCodec.ResizeRgba(rgba, cropWidth, cropHeight, frameWidth, frameHeight)
            ?? throw new InvalidDataException("This picture could not be scaled.");
        return Ps5ImageCodec.EncodeOpaquePng(scaled, frameWidth, frameHeight);
    }

    /// <summary>True when the bytes are an ATRAC9 sound file (.at9), the only kind the console plays as title music.</summary>
    public static bool IsAtrac9(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12 || !file.StartsWith("RIFF"u8) || !file.Slice(8, 4).SequenceEqual("WAVE"u8)) return false;
        long at = 12;
        bool format = false;
        while (at + 8 <= file.Length)
        {
            ReadOnlySpan<byte> chunk = file[(int)at..];
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (chunk.StartsWith("fmt "u8))
            {
                if (size < 40 || chunk.Length < 48 || BinaryPrimitives.ReadUInt16LittleEndian(chunk[8..]) != 0xFFFE ||
                    !chunk.Slice(32, 16).SequenceEqual(Atrac9Id)) return false;
                format = true;
            }
            else if (chunk.StartsWith("data"u8)) return format && size > 0;
            at += 8 + size + (size & 1);
        }
        return false;
    }
}
