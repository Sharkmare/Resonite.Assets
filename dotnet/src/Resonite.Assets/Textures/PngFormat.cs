using System.Buffers.Binary;
using System.Text;

namespace Resonite.Assets.Textures;

public enum PngColourType : byte
{
    Gray = 0,
    Rgb = 2,
    Palette = 3,
    GrayAlpha = 4,
    Rgba = 6,
}

/// What the file said besides its samples. Gamma, sRGB intent and the ICC profile are read and kept, never applied.
public sealed class PngInfo
{
    public required PngColourType ColourType { get; init; }
    public required int BitDepth { get; init; }
    public bool Interlaced { get; init; }
    /// gAMA: the file's gamma times 100000.
    public uint? Gamma { get; init; }
    /// sRGB: the rendering intent, 0 to 3.
    public byte? SrgbIntent { get; init; }
    public string? IccProfileName { get; init; }
    /// iCCP, inflated.
    public byte[]? IccProfile { get; init; }
    /// tRNS on a gray or RGB image: the one colour that is transparent, one sample or red, green, blue, at the stored depth.
    public ushort[]? TransparentColour { get; init; }
    public int PaletteSize { get; init; }
    /// Ancillary chunks the reader does not interpret, by name, in file order.
    public IReadOnlyList<string> SkippedChunks { get; init; } = [];
    /// Ancillary chunks dropped because they failed their CRC, by name, in file order.
    public IReadOnlyList<string> DamagedChunks { get; init; } = [];
}

public sealed record PngImage(PixelImage Pixels, PngInfo Info)
{
    /// The colour key becomes alpha 0, every other texel opaque; images without a key come back unchanged.
    public PixelImage WithTransparentColourAsAlpha()
    {
        if (Info.TransparentColour is not { } key) return Pixels;
        PixelImage source = Pixels;
        var layout = source.Layout == PixelLayout.Gray ? PixelLayout.GrayAlpha : PixelLayout.Rgba;
        var target = new PixelImage(source.Width, source.Height, layout, source.BitDepth);
        int scale = source.BitDepth == 8 && Info.BitDepth < 8 ? 255 / ((1 << Info.BitDepth) - 1) : 1;
        int colourChannels = source.Channels;
        int bytesPerSample = source.BytesPerSample;
        int sourceBytes = colourChannels * bytesPerSample;
        int targetBytes = sourceBytes + bytesPerSample;
        int pixelCount = source.Width * source.Height;
        for (int pixel = 0; pixel < pixelCount; pixel++)
        {
            int sourceOffset = pixel * sourceBytes;
            int targetOffset = pixel * targetBytes;
            bool matches = true;
            for (int channel = 0; channel < colourChannels; channel++)
            {
                int offset = sourceOffset + channel * bytesPerSample;
                int value = bytesPerSample == 1 ? source.Samples[offset] : source.Samples[offset] << 8 | source.Samples[offset + 1];
                if (value != key[channel] * scale) matches = false;
            }
            Array.Copy(source.Samples, sourceOffset, target.Samples, targetOffset, sourceBytes);
            byte alpha = matches ? (byte)0 : (byte)0xFF;
            for (int part = 0; part < bytesPerSample; part++) target.Samples[targetOffset + sourceBytes + part] = alpha;
        }
        return target;
    }
}

public static partial class PngFormat
{
    public static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    private const int ChunkHeaderBytes = 8;
    private const int ChunkCrcBytes = 4;
    private const int MaxChunkLength = int.MaxValue;
    private const int MaxIccNameBytes = 79;

    public static bool IsPng(ReadOnlySpan<byte> bytes) => bytes.StartsWith(Signature);

    /// The Adam7 passes: first column, first row, column step, row step.
    private static readonly (int X, int Y, int StepX, int StepY)[] Adam7 =
    [
        (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2),
    ];

    private static int ChannelsOf(PngColourType colourType) => colourType switch
    {
        PngColourType.Gray => 1,
        PngColourType.Rgb => 3,
        PngColourType.Palette => 1,
        PngColourType.GrayAlpha => 2,
        _ => 4,
    };

    private static bool AllowsDepth(PngColourType colourType, int bitDepth) => colourType switch
    {
        PngColourType.Gray => bitDepth is 1 or 2 or 4 or 8 or 16,
        PngColourType.Palette => bitDepth is 1 or 2 or 4 or 8,
        _ => bitDepth is 8 or 16,
    };

    private static string ChunkName(uint type) =>
        string.Create(4, type, static (span, value) =>
        {
            for (int index = 0; index < 4; index++)
            {
                char letter = (char)((value >> (24 - index * 8)) & 0xFF);
                span[index] = letter is >= ' ' and <= '~' ? letter : '?';
            }
        });

    private static uint ChunkType(string name) => BinaryPrimitives.ReadUInt32BigEndian(Encoding.ASCII.GetBytes(name));

    private static readonly uint IhdrType = ChunkType("IHDR");
    private static readonly uint PlteType = ChunkType("PLTE");
    private static readonly uint IdatType = ChunkType("IDAT");
    private static readonly uint IendType = ChunkType("IEND");
    private static readonly uint TrnsType = ChunkType("tRNS");
    private static readonly uint GamaType = ChunkType("gAMA");
    private static readonly uint SrgbType = ChunkType("sRGB");
    private static readonly uint IccpType = ChunkType("iCCP");
    private static readonly uint CgbiType = ChunkType("CgBI");

    /// Bit 5 of a chunk name's first letter is clear (upper case) on a chunk a reader must understand.
    private static bool IsCritical(uint type) => (type & 0x20000000) == 0;
}
