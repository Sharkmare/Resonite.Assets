namespace Resonite.Assets.Textures;

public enum ImageFileFormat
{
    Png,
    Jpeg,
    Gif,
    WebP,
}

public sealed record DecodedImageFile(PixelImage Pixels, ImageFileFormat Format, PngInfo? Png, JpegInfo? Jpeg);

/// <summary>Sniffs the bytes, not the name or MIME type: textures named .jpg that hold a PNG are common.</summary>
public static class ImageFile
{
    private static readonly (string Name, byte[] Signature)[] OtherFormats =
    [
        ("GIF", "GIF8"u8.ToArray()),
        ("BMP", "BM"u8.ToArray()),
        ("TIFF", [0x49, 0x49, 0x2A, 0x00]),
        ("TIFF", [0x4D, 0x4D, 0x00, 0x2A]),
        ("DDS", "DDS "u8.ToArray()),
        ("KTX 2", [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB]),
        ("OpenEXR", [0x76, 0x2F, 0x31, 0x01]),
    ];

    public static DecodedImageFile Read(string path) => Read(File.ReadAllBytes(path));

    /// <summary>A PNG keeps its tRNS colour as metadata for PngImage.WithTransparentColourAsAlpha to apply.</summary>
    public static DecodedImageFile Read(byte[] file)
    {
        if (PngFormat.IsPng(file))
        {
            PngImage png = PngFormat.Read(file);
            return new DecodedImageFile(png.Pixels, ImageFileFormat.Png, png.Info, null);
        }
        if (JpegFormat.IsJpeg(file))
        {
            JpegImage jpeg = JpegFormat.Read(file);
            return new DecodedImageFile(jpeg.Pixels, ImageFileFormat.Jpeg, null, jpeg.Info);
        }
        throw new NotSupportedException($"The file is {Identify(file)}; this library decodes PNG and JPEG.");
    }

    private static string Identify(ReadOnlySpan<byte> file)
    {
        if (file.Length >= 12 && file.StartsWith("RIFF"u8) && file[8..12].SequenceEqual("WEBP"u8)) return "WebP";
        foreach (var (name, signature) in OtherFormats)
        {
            if (file.StartsWith(signature)) return name;
        }
        return "not a recognised image";
    }
}
