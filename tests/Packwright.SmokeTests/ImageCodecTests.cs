using Packwright.Core.Services;

namespace Packwright.SmokeTests;

/// <summary>
/// PNG and DDS pictures are read and written correctly: PNG round trips exactly, a BC7 texture decodes close to the
/// picture it was made from, icons resize to the size asked for, and data that is not a picture is refused cleanly.
/// Usage: SmokeTests image-codec
/// </summary>
internal static class ImageCodecTests
{
    private static int _failures;

    public static int Run()
    {
        const int width = 37, height = 23;
        byte[] rgba = Pattern(width, height);

        byte[] png = Ps5ImageCodec.EncodePng(rgba, width, height);
        Check("PNG starts with the PNG signature", png.Length > 8 && png[1] == (byte)'P' && png[2] == (byte)'N' && png[3] == (byte)'G');
        (byte[] back, int w, int h) = Ps5ImageCodec.DecodeToRgba(png);
        Check("PNG round trip keeps the size", w == width && h == height);
        Check("PNG round trip keeps every pixel, alpha included", back.AsSpan().SequenceEqual(rgba));

        byte[] dds = Ps5DdsEncoder.EncodePng(png);
        (byte[] decoded, int dw, int dh) = Ps5ImageCodec.DecodeDdsToRgba(new MemoryStream(dds));
        Check("DDS made from a PNG decodes to the same size", dw == width && dh == height);
        double error = MeanError(decoded, rgba);
        Check($"DDS decodes close to the original (mean error {error:0.00})", error < 6);

        byte[] ddsPng = Ps5ImageCodec.DecodeDdsToPng(new MemoryStream(dds));
        (byte[] fromDdsPng, _, _) = Ps5ImageCodec.DecodeToRgba(ddsPng);
        Check("DDS to PNG gives the same pixels as DDS to RGBA", fromDdsPng.AsSpan().SequenceEqual(decoded));

        var icon = Ps5ImageCodec.DecodePngToRgba(png, 16, 16);
        Check("an icon resizes to the size asked for", icon is { Width: 16, Height: 16 } && icon.Bytes.Length == 16 * 16 * 4);
        var same = Ps5ImageCodec.DecodePngToRgba(png, width, height);
        Check("an icon already the right size keeps its pixels", same is not null && same.Bytes.AsSpan().SequenceEqual(rgba));
        byte[] opaque = Pattern(width, height, opaqueOnly: true);
        var shrunk = Ps5ImageCodec.DecodePngToRgba(Ps5ImageCodec.EncodePng(opaque, width, height), 8, 8);
        Check("a resized opaque icon stays opaque", shrunk is not null && Enumerable.Range(0, 64).All(i => shrunk.Bytes[i * 4 + 3] == 255));

        byte[] junk = "this is not a picture"u8.ToArray();
        Check("data that is not a picture gives no icon", Ps5ImageCodec.DecodePngToRgba(junk, 16, 16) is null);
        Check("data that is not a picture is refused with InvalidDataException", Throws<InvalidDataException>(() => Ps5DdsEncoder.EncodePng(junk)));
        Check("a cut-off PNG gives a picture or a clean refusal",
            Throws<InvalidDataException>(() => Ps5ImageCodec.DecodeToRgba(png[..(png.Length / 2)])) || Ps5ImageCodec.DecodePngToRgba(png[..(png.Length / 2)], 8, 8) is not null);

        Console.WriteLine(_failures == 0 ? "\nALL PASSED" : $"\n{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    // Smooth colour gradients with a range of alpha values, including fully transparent pixels.
    private static byte[] Pattern(int width, int height, bool opaqueOnly = false)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                rgba[i] = (byte)(x * 255 / (width - 1));
                rgba[i + 1] = (byte)(y * 255 / (height - 1));
                rgba[i + 2] = (byte)((x + y) * 255 / (width + height - 2));
                rgba[i + 3] = opaqueOnly ? (byte)255 : (byte)(x < 3 ? 0 : 128 + y * 127 / (height - 1));
            }
        return rgba;
    }

    private static double MeanError(byte[] a, byte[] b)
    {
        long total = 0;
        for (int i = 0; i < a.Length; i++) total += Math.Abs(a[i] - b[i]);
        return total / (double)a.Length;
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static void Check(string what, bool ok)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }
}
