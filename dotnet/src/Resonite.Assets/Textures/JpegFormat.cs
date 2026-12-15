using System.Buffers.Binary;

namespace Resonite.Assets.Textures;

public enum JpegColourTransform
{
    None,
    /// <summary>Three components converted from YCbCr with the JFIF equations.</summary>
    YCbCr,
    /// <summary>Three components already RGB: an Adobe APP14 transform of 0, or components named 'R', 'G', 'B'.</summary>
    Rgb,
}

/// <summary>What the file said besides its samples, the EXIF orientation and ICC profile kept but never applied.</summary>
public sealed class JpegInfo
{
    public required bool Progressive { get; init; }
    public required int Components { get; init; }
    /// <summary>Each component's horizontal and vertical sampling factors, in frame order: "2x2,1x1,1x1" is 4:2:0.</summary>
    public required string Sampling { get; init; }
    public required JpegColourTransform ColourTransform { get; init; }
    public int RestartInterval { get; init; }
    public int Scans { get; init; }
    /// <summary>EXIF tag 0x0112, 1 to 8, telling a viewer how to turn the stored image before showing it.</summary>
    public int? Orientation { get; init; }
    /// <summary>APP2 ICC_PROFILE chunks joined in sequence order.</summary>
    public byte[]? IccProfile { get; init; }
    /// <summary>Markers this reader does not interpret, as two hex digits, in file order.</summary>
    public IReadOnlyList<string> SkippedMarkers { get; init; } = [];
}

public sealed record JpegImage(PixelImage Pixels, JpegInfo Info);

/// <summary>Huffman-coded JPEG (ITU-T T.81), sequential and progressive, 8-bit gray or three components.</summary>
public static partial class JpegFormat
{
    /// <summary>What this reader refuses, by name, with NotSupportedException.</summary>
    public static IReadOnlyList<string> Unsupported { get; } =
    [
        "arithmetic coding (SOF9 to SOF15, DAC)",
        "12-bit and 16-bit sample precision",
        "lossless JPEG (SOF3, SOF7, SOF11, SOF15)",
        "hierarchical JPEG (SOF5 to SOF7, SOF13 to SOF15, DHP, EXP)",
        "four-component CMYK and YCCK",
        "two-component images",
        "a frame height given later by a DNL marker",
        "sampling factors that do not divide the largest one",
    ];

    private const byte MarkerPrefix = 0xFF;
    private const byte Soi = 0xD8;
    private const byte Eoi = 0xD9;
    private const byte Sos = 0xDA;
    private const byte Dqt = 0xDB;
    private const byte Dnl = 0xDC;
    private const byte Dri = 0xDD;
    private const byte Dht = 0xC4;
    private const byte Dac = 0xCC;
    private const byte Rst0 = 0xD0;
    private const byte Rst7 = 0xD7;
    private const byte App0 = 0xE0;
    private const byte App1 = 0xE1;
    private const byte App2 = 0xE2;
    private const byte App14 = 0xEE;
    private const int BlockSize = 64;
    private const int MaxSamplingFactor = 4;
    private const int MaxBlocksInMcu = 10;
    private const int ExifOrientationTag = 0x0112;

    /// <summary>The zig-zag scan: entry k is the natural (row-major) position of the k-th coefficient in a scan.</summary>
    private static readonly byte[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55,
        62, 63,
    ];

    public static bool IsJpeg(ReadOnlySpan<byte> bytes) => bytes.Length >= 3 && bytes[0] == MarkerPrefix && bytes[1] == Soi && bytes[2] == MarkerPrefix;

    public static JpegImage Read(string path) => Read(File.ReadAllBytes(path));

    /// <summary>Corrupt or truncated data raises InvalidDataException, Unsupported features NotSupportedException.</summary>
    public static JpegImage Read(byte[] file)
    {
        var decoder = new Decoder(file);
        decoder.ReadMarkers();
        return decoder.Finish();
    }

    private sealed class Component
    {
        public required int Id { get; init; }
        public required int Horizontal { get; init; }
        public required int Vertical { get; init; }
        public required int QuantTable { get; init; }
        /// <summary>Blocks across and down that hold image data, and the padded counts an interleaved MCU grid covers.</summary>
        public int BlocksWide { get; set; }
        public int BlocksHigh { get; set; }
        public int BlocksPerLine { get; set; }
        public int BlocksPerColumn { get; set; }
        /// <summary>The component's own size in samples, before upsampling: ceil(image size * factor / largest factor).</summary>
        public int SampleWidth { get; set; }
        public int SampleHeight { get; set; }
        public short[] Coefficients { get; set; } = [];
        /// <summary>The quantisation table as it was when the component's first scan began, in natural order.</summary>
        public ushort[]? LatchedQuant { get; set; }
        public int DcPredictor { get; set; }
        public int DcTable { get; set; }
        public int AcTable { get; set; }
    }

    private static int ReadUInt16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);

    private static int Read16(ReadOnlySpan<byte> bytes, int offset, bool littleEndian) =>
        littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]) : BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);

    /// <summary>Tag 0x0112 of IFD0 in an APP1 "Exif\0\0" segment, either byte order, or null if absent or malformed.</summary>
    private static int? ExifOrientation(ReadOnlySpan<byte> segment)
    {
        if (!segment.StartsWith("Exif\0\0"u8)) return null;
        ReadOnlySpan<byte> tiff = segment[6..];
        if (tiff.Length < 8) return null;
        bool little = tiff[0] == 'I' && tiff[1] == 'I';
        if (!little && !(tiff[0] == 'M' && tiff[1] == 'M')) return null;
        long ifd = little ? BinaryPrimitives.ReadUInt32LittleEndian(tiff[4..]) : BinaryPrimitives.ReadUInt32BigEndian(tiff[4..]);
        if (ifd < 8 || ifd + 2 > tiff.Length) return null;
        int entries = Read16(tiff, (int)ifd, little);
        for (int entry = 0; entry < entries; entry++)
        {
            int offset = (int)ifd + 2 + entry * 12;
            if (offset + 12 > tiff.Length) return null;
            if (Read16(tiff, offset, little) != ExifOrientationTag) continue;
            int value = Read16(tiff, offset + 8, little);
            return value is >= 1 and <= 8 ? value : null;
        }
        return null;
    }
}
