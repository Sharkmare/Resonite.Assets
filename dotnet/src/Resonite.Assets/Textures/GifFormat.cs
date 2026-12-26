using System.Buffers.Binary;
using System.Text;

namespace Resonite.Assets.Textures;

public enum GifDispose : byte
{
    Unspecified = 0,
    DoNotDispose = 1,
    RestoreToBackground = 2,
    RestoreToPrevious = 3,
}

/// <summary>One image descriptor with the graphic control extension before it, as the file stores them.</summary>
public sealed record GifFrameControl(
    int X, int Y, int Width, int Height, bool Interlaced, ushort DelayCentiseconds, byte DisposeValue, int? TransparentIndex, bool UserInput, bool LocalPalette)
{
    /// <summary>Values 4 to 7 are undefined by the specification, and read as Unspecified.</summary>
    public GifDispose Dispose => DisposeValue <= (byte)GifDispose.RestoreToPrevious ? (GifDispose)DisposeValue : GifDispose.Unspecified;
}

public sealed record GifInfo(
    string Version, int Width, int Height, byte BackgroundIndex, byte PixelAspectRatio, byte[]? GlobalPalette, int? NetscapeLoopCount, IReadOnlyList<string> Comments);

public sealed record GifImage(AnimatedImage Animation, GifInfo Info, IReadOnlyList<GifFrameControl> Controls);

/// <summary>GIF read in .NET with no imaging library, every frame composited onto the logical screen as RGBA.</summary>
public static partial class GifFormat
{
    private const int HeaderBytes = 6;
    private const int ScreenDescriptorBytes = 7;
    private const byte ExtensionIntroducer = 0x21;
    private const byte ImageSeparator = 0x2C;
    private const byte Trailer = 0x3B;
    private const byte GraphicControlLabel = 0xF9;
    private const byte CommentLabel = 0xFE;
    private const byte ApplicationLabel = 0xFF;
    private const int GraphicControlBytes = 4;
    private const int ImageDescriptorBytes = 9;
    private const int ApplicationIdentifierBytes = 11;
    private const int RgbBytes = 3;
    private const int RgbaBytes = 4;
    private static readonly int[] InterlaceStarts = [0, 4, 2, 1];
    private static readonly int[] InterlaceSteps = [8, 8, 4, 2];

    public static bool IsGif(ReadOnlySpan<byte> bytes) => bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8);

    public static GifImage Read(string path) => Read(File.ReadAllBytes(path));

    /// <summary>With no NETSCAPE loop extension a GIF plays once, and N repeats mean N + 1 plays.</summary>
    public static GifImage Read(byte[] file)
    {
        if (!IsGif(file)) throw new InvalidDataException("The file does not start with GIF87a or GIF89a.");
        var reader = new Reader(file) { Position = HeaderBytes };
        ReadOnlySpan<byte> screen = reader.Take(ScreenDescriptorBytes, "the logical screen descriptor");
        int width = BinaryPrimitives.ReadUInt16LittleEndian(screen), height = BinaryPrimitives.ReadUInt16LittleEndian(screen[2..]);
        byte packed = screen[4];
        if (width == 0 || height == 0) throw new InvalidDataException($"The logical screen is {width}x{height}.");
        if ((long)width * height * RgbaBytes > Array.MaxLength)
            throw new InvalidDataException($"The logical screen at byte {HeaderBytes} is {width}x{height}, too large for one RGBA canvas.");
        byte[]? globalPalette = (packed & 0x80) != 0 ? reader.Take(RgbBytes << ((packed & 7) + 1), "the global colour table").ToArray() : null;

        var comments = new List<string>();
        var frames = new List<AnimationFrame>();
        var controls = new List<GifFrameControl>();
        var canvas = new byte[width * height * RgbaBytes];
        int? loopCount = null;
        GraphicControl? pending = null;
        bool sawTrailer = false;
        while (!reader.AtEnd && !sawTrailer)
        {
            int introducerAt = reader.Position;
            byte introducer = reader.Take(1, "a block")[0];
            switch (introducer)
            {
                case Trailer:
                    sawTrailer = true;
                    break;
                case ExtensionIntroducer:
                    byte label = reader.Take(1, "an extension label")[0];
                    switch (label)
                    {
                        case GraphicControlLabel:
                            ReadOnlySpan<byte> block = reader.SubBlock("a graphic control extension");
                            if (block.Length != GraphicControlBytes)
                                throw new InvalidDataException($"The graphic control extension at byte {introducerAt} holds {block.Length} bytes, not {GraphicControlBytes}.");
                            pending = new GraphicControl(
                                (byte)(block[0] >> 2 & 7), (block[0] & 2) != 0, (block[0] & 1) != 0 ? block[3] : null, BinaryPrimitives.ReadUInt16LittleEndian(block[1..]));
                            reader.SkipSubBlocks();
                            break;
                        case CommentLabel:
                            comments.Add(Encoding.Latin1.GetString(reader.JoinSubBlocks("a comment")));
                            break;
                        case ApplicationLabel:
                            ReadOnlySpan<byte> identifier = reader.SubBlock("an application extension");
                            byte[] data = reader.JoinSubBlocks("an application extension");
                            if (identifier.Length == ApplicationIdentifierBytes && data.Length >= 3 && data[0] == 1 &&
                                (identifier.StartsWith("NETSCAPE2.0"u8) || identifier.StartsWith("ANIMEXTS1.0"u8)))
                                loopCount = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1));
                            break;
                        default:
                            reader.SkipSubBlocks();
                            break;
                    }
                    break;
                case ImageSeparator:
                    GraphicControl control = pending ?? default;
                    pending = null;
                    frames.Add(ReadFrame(reader, file, introducerAt, frames.Count, width, height, globalPalette, control, canvas, controls));
                    break;
                default:
                    throw new InvalidDataException($"Byte {introducerAt} is 0x{introducer:X2}, not a block introducer.");
            }
        }
        if (frames.Count == 0) throw new InvalidDataException("The file holds no image.");
        var info = new GifInfo(Encoding.ASCII.GetString(file, 3, 3), width, height, screen[5], screen[6], globalPalette, loopCount, comments);
        int plays = loopCount switch { null => 1, 0 => 0, var repeats => repeats.Value + 1 };
        return new GifImage(new AnimatedImage(frames, plays, ImageFileFormat.Gif), info, controls);
    }

    private readonly record struct GraphicControl(byte DisposeValue, bool UserInput, int? TransparentIndex, ushort DelayCentiseconds);

    private static AnimationFrame ReadFrame(
        Reader reader, byte[] file, int startsAt, int index, int width, int height, byte[]? globalPalette, GraphicControl control, byte[] canvas, List<GifFrameControl> controls)
    {
        ReadOnlySpan<byte> descriptor = reader.Take(ImageDescriptorBytes, "an image descriptor");
        int x = BinaryPrimitives.ReadUInt16LittleEndian(descriptor), y = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[2..]);
        int frameWidth = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[4..]), frameHeight = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[6..]);
        byte packed = descriptor[8];
        if (frameWidth == 0 || frameHeight == 0 || x + frameWidth > width || y + frameHeight > height)
            throw new InvalidDataException($"Frame {index} is {frameWidth}x{frameHeight} at ({x}, {y}), outside the {width}x{height} logical screen.");
        bool local = (packed & 0x80) != 0, interlaced = (packed & 0x40) != 0;
        byte[]? palette = local ? reader.Take(RgbBytes << ((packed & 7) + 1), "a local colour table").ToArray() : globalPalette;
        if (palette == null) throw new InvalidDataException($"Frame {index} has no local colour table and the file has no global one.");
        int minimumCodeSize = reader.Take(1, "the LZW minimum code size")[0];
        byte[] indices = DecodeLzw(reader.JoinSubBlocks("the image data"), minimumCodeSize, frameWidth * frameHeight, index);
        int paletteSize = palette.Length / RgbBytes;
        var frameControl = new GifFrameControl(x, y, frameWidth, frameHeight, interlaced, control.DelayCentiseconds, control.DisposeValue, control.TransparentIndex, control.UserInput, local);
        controls.Add(frameControl);

        GifDispose dispose = frameControl.Dispose;
        byte[]? before = dispose == GifDispose.RestoreToPrevious ? CopyRegion(canvas, width, x, y, frameWidth, frameHeight) : null;
        for (int row = 0; row < frameHeight; row++)
        {
            int canvasRow = y + (interlaced ? InterlacedRow(row, frameHeight) : row);
            for (int column = 0; column < frameWidth; column++)
            {
                int paletteIndex = indices[row * frameWidth + column];
                if (paletteIndex == control.TransparentIndex) continue;
                if (paletteIndex >= paletteSize)
                    throw new InvalidDataException($"Frame {index} uses colour {paletteIndex}, and its table holds {paletteSize}.");
                int to = (canvasRow * width + x + column) * RgbaBytes;
                canvas[to] = palette[paletteIndex * RgbBytes];
                canvas[to + 1] = palette[paletteIndex * RgbBytes + 1];
                canvas[to + 2] = palette[paletteIndex * RgbBytes + 2];
                canvas[to + 3] = byte.MaxValue;
            }
        }
        var snapshot = new PixelImage(width, height, PixelLayout.Rgba, 8, (byte[])canvas.Clone());
        if (dispose == GifDispose.RestoreToBackground) ClearRegion(canvas, width, x, y, frameWidth, frameHeight);
        else if (before != null) RestoreRegion(canvas, width, x, y, frameWidth, frameHeight, before);
        return new AnimationFrame(snapshot, FrameDelay.FromCentiseconds(control.DelayCentiseconds));
    }

    /// <summary>Interlaced rows arrive as four passes, from rows 0, 4, 2 and 1 in steps of 8, 8, 4 and 2.</summary>
    private static int InterlacedRow(int storedRow, int height)
    {
        for (int pass = 0; pass < InterlaceStarts.Length; pass++)
        {
            int rowsInPass = (height - InterlaceStarts[pass] + InterlaceSteps[pass] - 1) / InterlaceSteps[pass];
            if (storedRow < rowsInPass) return InterlaceStarts[pass] + storedRow * InterlaceSteps[pass];
            storedRow -= rowsInPass;
        }
        throw new InvalidOperationException("The stored row lies past the last pass.");
    }

    private static byte[] CopyRegion(byte[] canvas, int canvasWidth, int x, int y, int width, int height)
    {
        int rowBytes = width * RgbaBytes;
        var copy = new byte[rowBytes * height];
        for (int row = 0; row < height; row++) Array.Copy(canvas, ((y + row) * canvasWidth + x) * RgbaBytes, copy, row * rowBytes, rowBytes);
        return copy;
    }

    private static void RestoreRegion(byte[] canvas, int canvasWidth, int x, int y, int width, int height, byte[] copy)
    {
        int rowBytes = width * RgbaBytes;
        for (int row = 0; row < height; row++) Array.Copy(copy, row * rowBytes, canvas, ((y + row) * canvasWidth + x) * RgbaBytes, rowBytes);
    }

    private static void ClearRegion(byte[] canvas, int canvasWidth, int x, int y, int width, int height)
    {
        for (int row = 0; row < height; row++) Array.Clear(canvas, ((y + row) * canvasWidth + x) * RgbaBytes, width * RgbaBytes);
    }

    private sealed class Reader(byte[] file)
    {
        public int Position { get; set; }

        public bool AtEnd => Position >= file.Length;

        public ReadOnlySpan<byte> Take(int count, string what)
        {
            if (Position + count > file.Length) throw new InvalidDataException($"The file ends inside {what}, at byte {file.Length}.");
            ReadOnlySpan<byte> bytes = file.AsSpan(Position, count);
            Position += count;
            return bytes;
        }

        /// <summary>The next data sub-block, or an empty one at the terminator.</summary>
        public ReadOnlySpan<byte> SubBlock(string what) => Take(Take(1, what)[0], what);

        public void SkipSubBlocks()
        {
            while (SubBlock("a data sub-block").Length != 0) { }
        }

        public byte[] JoinSubBlocks(string what)
        {
            var joined = new MemoryStream();
            for (ReadOnlySpan<byte> block = SubBlock(what); block.Length != 0; block = SubBlock(what)) joined.Write(block);
            return joined.ToArray();
        }
    }
}
