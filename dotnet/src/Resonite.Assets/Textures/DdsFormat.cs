using System.Buffers.Binary;

namespace Resonite.Assets.Textures;

// Uncompressed layouts with the legacy header, as the engine's Pfim refuses DX10 for half floats.
public enum DdsStorage
{
    Bgra8,
    Rgba16F,
    Rgba32F,
}

public static class DdsStorages
{
    public static readonly DdsStorage[] SmallestFirst = [DdsStorage.Bgra8, DdsStorage.Rgba16F, DdsStorage.Rgba32F];

    public static string Name(this DdsStorage storage) => storage switch
    {
        DdsStorage.Bgra8 => "bgra8",
        DdsStorage.Rgba16F => "rgba16f",
        _ => "rgba32f",
    };

    public static DdsStorage Parse(string name)
    {
        foreach (DdsStorage storage in SmallestFirst)
        {
            if (storage.Name() == name.ToLowerInvariant()) return storage;
        }
        throw new ArgumentException($"Unknown DDS storage '{name}': choose from {string.Join(", ", SmallestFirst.Select(Name))}.", nameof(name));
    }

    // The TextureFormat the engine's Bitmap2D reports for a file of this storage.
    public static string EngineFormat(this DdsStorage storage) => storage switch
    {
        DdsStorage.Bgra8 => "BGRA32",
        DdsStorage.Rgba16F => "RGBAHalf",
        _ => "RGBAFloat",
    };

    public static int BytesPerChannel(this DdsStorage storage) => storage switch
    {
        DdsStorage.Bgra8 => 1,
        DdsStorage.Rgba16F => 2,
        _ => 4,
    };

    public static float Quantize(float value, DdsStorage storage) => storage switch
    {
        DdsStorage.Bgra8 => DdsFormat.ToByte(value) / 255f,
        DdsStorage.Rgba16F => (float)(Half)value,
        _ => value,
    };

    public static RgbaImage Quantize(RgbaImage image, DdsStorage storage)
    {
        var quantized = new float[image.Pixels.Length];
        for (int index = 0; index < quantized.Length; index++) quantized[index] = Quantize(image.Pixels[index], storage);
        return new RgbaImage(image.Width, image.Height, quantized);
    }

    public static bool HoldsExactly(RgbaImage image, DdsStorage storage)
    {
        if (storage == DdsStorage.Rgba32F) return true;
        foreach (float value in image.Pixels)
        {
            // Bit for bit, so a NaN or -0 that bgra8 alters, or a NaN payload half changes, is not held.
            if (BitConverter.SingleToInt32Bits(Quantize(value, storage)) != BitConverter.SingleToInt32Bits(value)) return false;
        }
        return true;
    }

    // The smallest storage holding every image exactly, or a requested one that is larger, never smaller.
    public static DdsStorage Choose(IEnumerable<RgbaImage> images, DdsStorage? requested = null)
    {
        var all = images.ToList();
        DdsStorage exact = SmallestFirst.First(storage => all.All(image => HoldsExactly(image, storage)));
        if (requested is null) return exact;
        if (requested.Value < exact)
            throw new ArgumentException($"Storage {requested.Value.Name()} cannot hold these images exactly; the smallest that can is {exact.Name()}.", nameof(requested));
        return requested.Value;
    }
}

public readonly record struct MipSize(int Width, int Height)
{
    public override string ToString() => $"{Width}x{Height}";
}

public sealed record DdsLevelPayload(int Width, int Height, ReadOnlyMemory<byte> Bytes);

public sealed record DdsPayloads(DdsStorage Storage, IReadOnlyList<DdsLevelPayload> Levels);

public sealed record DdsImage(DdsStorage Storage, IReadOnlyList<RgbaImage> Levels);

public static class DdsFormat
{
    private static ReadOnlySpan<byte> Magic => "DDS "u8;
    private const int HeaderSize = 124;
    private const int PixelFormatSize = 32;
    private const int FileHeaderLength = 4 + HeaderSize;
    private const int PixelFormatOffset = 4 + 72;
    private const uint DdsdCaps = 0x1, DdsdHeight = 0x2, DdsdWidth = 0x4, DdsdPitch = 0x8, DdsdPixelFormat = 0x1000, DdsdMipMapCount = 0x20000;
    private const uint DdsdDepth = 0x800000, DdsCaps2Cubemap = 0x200, DdsCaps2Volume = 0x200000;
    private const int DepthOffset = 24, MipCountOffset = 28, Caps2Offset = 112;
    private const uint DdsCapsComplex = 0x8, DdsCapsTexture = 0x1000, DdsCapsMipMap = 0x400000;
    private const uint DdpfAlphaPixels = 0x1, DdpfFourCC = 0x4, DdpfRgb = 0x40;
    private static readonly uint[] Bgra8Masks = [0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000];
    private const uint FourCCRgba16F = 113, FourCCRgba32F = 116;
    private const int Bgra8BitCount = 32;

    public static bool IsDds(ReadOnlySpan<byte> file) => file.Length >= Magic.Length && file[..Magic.Length].SequenceEqual(Magic);

    // The engine's chain (Bitmap2DBase.MipmapLevels): halve with floor, clamp each axis at 1, stop at 1x1.
    public static IReadOnlyList<MipSize> MipSizes(int width, int height)
    {
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width), $"Size must be positive, got {width}x{height}.");
        var sizes = new List<MipSize> { new(width, height) };
        while (width > 1 || height > 1)
        {
            width = Math.Max(1, width / 2);
            height = Math.Max(1, height / 2);
            sizes.Add(new MipSize(width, height));
        }
        return sizes;
    }

    // A partial chain makes the engine fall back to FreeImage, which keeps only the first level.
    public static void ValidateChain(IReadOnlyList<RgbaImage> levels)
    {
        if (levels.Count == 0) throw new ArgumentException("A DDS needs at least one level.", nameof(levels));
        var expected = MipSizes(levels[0].Width, levels[0].Height);
        if (levels.Count != expected.Count)
            throw new ArgumentException($"{expected[0]} needs {expected.Count} levels down to 1x1, got {levels.Count}.", nameof(levels));
        for (int index = 1; index < levels.Count; index++)
        {
            if (levels[index].Width != expected[index].Width || levels[index].Height != expected[index].Height)
                throw new ArgumentException($"Level {index} is {levels[index].Width}x{levels[index].Height}, expected {expected[index]}.", nameof(levels));
        }
    }

    public static DdsImage Read(string path) => Decode(File.ReadAllBytes(path));

    public static void Write(string path, DdsStorage storage, IReadOnlyList<RgbaImage> levels) => File.WriteAllBytes(path, Encode(storage, levels));

    public static byte[] Encode(DdsStorage storage, IReadOnlyList<RgbaImage> levels)
    {
        ValidateChain(levels);
        int width = levels[0].Width, height = levels[0].Height;
        int bytesPerTexel = RgbaImage.Channels * storage.BytesPerChannel();
        long payloadLength = levels.Sum(level => (long)level.Width * level.Height * bytesPerTexel);
        var file = new byte[checked(FileHeaderLength + (int)payloadLength)];
        Span<byte> header = file;
        Magic.CopyTo(header);
        uint flags = DdsdCaps | DdsdHeight | DdsdWidth | DdsdPixelFormat | DdsdPitch;
        uint caps = DdsCapsTexture;
        if (levels.Count > 1)
        {
            flags |= DdsdMipMapCount;
            caps |= DdsCapsComplex | DdsCapsMipMap;
        }
        WriteUInt32(header, 4, HeaderSize);
        WriteUInt32(header, 8, flags);
        WriteUInt32(header, 12, (uint)height);
        WriteUInt32(header, 16, (uint)width);
        WriteUInt32(header, 20, (uint)(width * bytesPerTexel));
        WriteUInt32(header, 28, (uint)levels.Count);
        WriteUInt32(header, PixelFormatOffset, PixelFormatSize);
        if (storage == DdsStorage.Bgra8)
        {
            WriteUInt32(header, PixelFormatOffset + 4, DdpfRgb | DdpfAlphaPixels);
            WriteUInt32(header, PixelFormatOffset + 12, Bgra8BitCount);
            for (int mask = 0; mask < Bgra8Masks.Length; mask++) WriteUInt32(header, PixelFormatOffset + 16 + mask * 4, Bgra8Masks[mask]);
        }
        else
        {
            WriteUInt32(header, PixelFormatOffset + 4, DdpfFourCC);
            WriteUInt32(header, PixelFormatOffset + 8, storage == DdsStorage.Rgba16F ? FourCCRgba16F : FourCCRgba32F);
        }
        WriteUInt32(header, PixelFormatOffset + PixelFormatSize, caps);

        int offset = FileHeaderLength;
        foreach (RgbaImage level in levels) offset += WriteLevel(file.AsSpan(offset), level, storage);
        return file;
    }

    private static int WriteLevel(Span<byte> destination, RgbaImage level, DdsStorage storage)
    {
        float[] pixels = level.Pixels;
        switch (storage)
        {
            case DdsStorage.Bgra8:
                for (int texel = 0; texel < pixels.Length; texel += RgbaImage.Channels)
                {
                    destination[texel] = ToByte(pixels[texel + 2]);
                    destination[texel + 1] = ToByte(pixels[texel + 1]);
                    destination[texel + 2] = ToByte(pixels[texel]);
                    destination[texel + 3] = ToByte(pixels[texel + 3]);
                }
                return pixels.Length;
            case DdsStorage.Rgba16F:
                for (int index = 0; index < pixels.Length; index++)
                    BinaryPrimitives.WriteHalfLittleEndian(destination[(index * 2)..], (Half)pixels[index]);
                return pixels.Length * 2;
            default:
                for (int index = 0; index < pixels.Length; index++)
                    BinaryPrimitives.WriteSingleLittleEndian(destination[(index * 4)..], pixels[index]);
                return pixels.Length * 4;
        }
    }

    // .NET's float to byte conversion saturates, so a NaN becomes 0.
    internal static byte ToByte(float value) => (byte)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f);

    private static void WriteUInt32(Span<byte> target, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(target[offset..], value);

    private static uint ReadUInt32(ReadOnlySpan<byte> source, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(source[offset..]);

    private static DdsStorage ReadStorage(ReadOnlySpan<byte> file)
    {
        uint pixelFlags = ReadUInt32(file, PixelFormatOffset + 4);
        uint fourCC = ReadUInt32(file, PixelFormatOffset + 8);
        uint bitCount = ReadUInt32(file, PixelFormatOffset + 12);
        if ((pixelFlags & DdpfFourCC) != 0)
        {
            return fourCC switch
            {
                FourCCRgba16F => DdsStorage.Rgba16F,
                FourCCRgba32F => DdsStorage.Rgba32F,
                _ => throw new NotSupportedException($"DDS fourCC 0x{fourCC:x8} is not one of the uncompressed layouts this library reads."),
            };
        }
        bool bgraMasks = true;
        for (int mask = 0; mask < Bgra8Masks.Length; mask++) bgraMasks &= ReadUInt32(file, PixelFormatOffset + 16 + mask * 4) == Bgra8Masks[mask];
        if ((pixelFlags & DdpfRgb) != 0 && bitCount == Bgra8BitCount && bgraMasks) return DdsStorage.Bgra8;
        throw new NotSupportedException($"DDS pixel format flags 0x{pixelFlags:x} with {bitCount} bits is not one of the uncompressed layouts this library reads.");
    }

    public static DdsPayloads LevelPayloads(ReadOnlyMemory<byte> file)
    {
        ReadOnlySpan<byte> span = file.Span;
        if (span.Length < FileHeaderLength || !span[..4].SequenceEqual(Magic)) throw new InvalidDataException("Not a DDS file.");
        uint size = ReadUInt32(span, 4);
        if (size != HeaderSize) throw new InvalidDataException($"DDS header size {size}, expected {HeaderSize}.");
        uint height = ReadUInt32(span, 12), width = ReadUInt32(span, 16), mipCount = ReadUInt32(span, 28);
        if (width is 0 or > int.MaxValue || height is 0 or > int.MaxValue) throw new InvalidDataException($"DDS size {width}x{height}.");
        uint caps2 = ReadUInt32(span, Caps2Offset), depth = ReadUInt32(span, DepthOffset);
        if ((caps2 & (DdsCaps2Cubemap | DdsCaps2Volume)) != 0)
            throw new NotSupportedException($"DDS caps2 at byte {Caps2Offset} is 0x{caps2:x}: cubemaps and volume textures are not supported.");
        if ((ReadUInt32(span, 8) & DdsdDepth) != 0 && depth > 1)
            throw new NotSupportedException($"DDS depth at byte {DepthOffset} is {depth}: volume textures are not supported.");
        int fullChain = MipSizes((int)width, (int)height).Count;
        if (mipCount > fullChain)
            throw new InvalidDataException($"DDS mipmap count at byte {MipCountOffset} is {mipCount}, but a {width}x{height} image has at most {fullChain} levels.");
        DdsStorage storage = ReadStorage(span);
        long bytesPerTexel = RgbaImage.Channels * storage.BytesPerChannel();
        long offset = FileHeaderLength;
        var payloads = new List<DdsLevelPayload>();
        foreach (MipSize level in MipSizes((int)width, (int)height).Take((int)Math.Max(mipCount, 1u)))
        {
            Int128 length = (Int128)level.Width * level.Height * bytesPerTexel;
            if (offset + length > file.Length) throw new InvalidDataException("The DDS file ends inside its mip chain.");
            payloads.Add(new DdsLevelPayload(level.Width, level.Height, file.Slice((int)offset, (int)length)));
            offset += (long)length;
        }
        return new DdsPayloads(storage, payloads);
    }

    public static DdsImage Decode(ReadOnlyMemory<byte> file)
    {
        DdsPayloads payloads = LevelPayloads(file);
        var levels = new List<RgbaImage>();
        foreach (DdsLevelPayload payload in payloads.Levels)
        {
            var image = new RgbaImage(payload.Width, payload.Height);
            float[] pixels = image.Pixels;
            ReadOnlySpan<byte> bytes = payload.Bytes.Span;
            switch (payloads.Storage)
            {
                case DdsStorage.Bgra8:
                    for (int texel = 0; texel < pixels.Length; texel += RgbaImage.Channels)
                    {
                        pixels[texel] = bytes[texel + 2] / 255f;
                        pixels[texel + 1] = bytes[texel + 1] / 255f;
                        pixels[texel + 2] = bytes[texel] / 255f;
                        pixels[texel + 3] = bytes[texel + 3] / 255f;
                    }
                    break;
                case DdsStorage.Rgba16F:
                    for (int index = 0; index < pixels.Length; index++) pixels[index] = (float)BinaryPrimitives.ReadHalfLittleEndian(bytes[(index * 2)..]);
                    break;
                default:
                    for (int index = 0; index < pixels.Length; index++) pixels[index] = BinaryPrimitives.ReadSingleLittleEndian(bytes[(index * 4)..]);
                    break;
            }
            levels.Add(image);
        }
        return new DdsImage(payloads.Storage, levels);
    }
}
