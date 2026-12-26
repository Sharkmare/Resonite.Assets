using System.Buffers.Binary;

namespace Resonite.Assets.Textures;

public enum WebPCompression : byte
{
    Lossy,
    Lossless,
}

/// <summary>One ANMF as stored: the frame rectangle on the canvas and how it is blended and disposed.</summary>
public sealed record WebPFrameControl(
    int X, int Y, int Width, int Height, int DurationMilliseconds, bool Blend, bool DisposeToBackground, WebPCompression Compression, bool HasAlphaChunk);

/// <summary>Metadata chunks as stored, and the background colour in the BGRA order ANIM writes.</summary>
public sealed record WebPInfo(
    int CanvasWidth, int CanvasHeight, bool AlphaFlag, bool IsAnimated, uint? BackgroundBgra, byte[]? IccProfile, byte[]? Exif, byte[]? Xmp);

/// <summary>Exactly one of the still pixels and the animation is set.</summary>
public sealed record WebPImage(PixelImage? Still, AnimatedImage? Animation, WebPInfo Info, IReadOnlyList<WebPFrameControl> Controls, WebPCompression? StillCompression);

public static partial class WebPFormat
{
    private const int RiffHeaderBytes = 12;
    private const int ChunkHeaderBytes = 8;
    private const int ExtendedHeaderBytes = 10;
    private const int AnimationHeaderBytes = 6;
    private const int FrameHeaderBytes = 16;
    private const int RgbaBytes = 4;
    private const byte IccFlag = 0x20, AlphaFlag = 0x10, ExifFlag = 0x08, XmpFlag = 0x04, AnimationFlag = 0x02;
    private const int ExtendedSizeOffset = 4;

    public static bool IsWebP(ReadOnlySpan<byte> bytes) => bytes.Length >= RiffHeaderBytes && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8);

    public static WebPImage Read(string path) => Read(File.ReadAllBytes(path));

    public static WebPImage Read(byte[] file)
    {
        if (!IsWebP(file)) throw new InvalidDataException("The file does not start with RIFF and WEBP.");
        long riffSize = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(4));
        int end = (int)Math.Min(file.Length, riffSize + 8);
        var chunks = ReadChunks(file, RiffHeaderBytes, end);
        if (chunks.Count == 0) throw new InvalidDataException("The WebP file holds no chunk.");

        Chunk? extended = chunks.FirstOrDefault(chunk => chunk.Tag == "VP8X");
        if (extended == null) return ReadSimple(file, chunks);

        if (extended.Length < ExtendedHeaderBytes) throw new InvalidDataException($"The VP8X chunk holds {extended.Length} bytes, not {ExtendedHeaderBytes}.");
        ReadOnlySpan<byte> header = file.AsSpan(extended.Start, ExtendedHeaderBytes);
        byte flags = header[0];
        int canvasWidth = ReadUInt24(header[4..]) + 1, canvasHeight = ReadUInt24(header[7..]) + 1;
        if ((long)canvasWidth * canvasHeight * RgbaBytes > Array.MaxLength)
            throw new InvalidDataException($"The canvas at byte {extended.Start + ExtendedSizeOffset} is {canvasWidth}x{canvasHeight}, too large for one RGBA canvas.");
        byte[]? Payload(string tag) => chunks.FirstOrDefault(chunk => chunk.Tag == tag) is { } found ? file.AsSpan(found.Start, found.Length).ToArray() : null;
        byte[]? icc = Payload("ICCP"), exif = Payload("EXIF"), xmp = Payload("XMP ");
        bool animated = (flags & AnimationFlag) != 0;
        var info = new WebPInfo(canvasWidth, canvasHeight, (flags & AlphaFlag) != 0, animated, null, icc, exif, xmp);
        return animated ? ReadAnimation(file, chunks, info) : ReadStillExtended(file, chunks, info);
    }

    private sealed record Chunk(string Tag, int Start, int Length);

    private static List<Chunk> ReadChunks(byte[] file, int start, int end)
    {
        var chunks = new List<Chunk>();
        int position = start;
        while (position + ChunkHeaderBytes <= end)
        {
            string tag = System.Text.Encoding.ASCII.GetString(file, position, 4);
            long length = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(position + 4));
            int bodyStart = position + ChunkHeaderBytes;
            if (bodyStart + length > end) throw new InvalidDataException($"The {tag} chunk at byte {position} holds {length} bytes but the file ends at {end}.");
            chunks.Add(new Chunk(tag, bodyStart, (int)length));
            position = bodyStart + (int)length + ((int)length & 1);
        }
        return chunks;
    }

    private static int ReadUInt24(ReadOnlySpan<byte> bytes) => bytes[0] | bytes[1] << 8 | bytes[2] << 16;

    private static WebPImage ReadSimple(byte[] file, List<Chunk> chunks)
    {
        Chunk image = chunks.FirstOrDefault(chunk => chunk.Tag is "VP8 " or "VP8L") ?? throw new InvalidDataException("The WebP file holds no VP8 or VP8L chunk.");
        (PixelImage pixels, WebPCompression compression) = DecodeBitstream(file, image, null);
        var info = new WebPInfo(pixels.Width, pixels.Height, pixels.HasAlpha, false, null, null, null, null);
        return new WebPImage(pixels, null, info, [], compression);
    }

    private static WebPImage ReadStillExtended(byte[] file, List<Chunk> chunks, WebPInfo info)
    {
        int imageIndex = chunks.FindIndex(chunk => chunk.Tag is "VP8 " or "VP8L");
        if (imageIndex < 0) throw new InvalidDataException("The WebP file holds no VP8 or VP8L chunk.");
        Chunk? alpha = chunks.FirstOrDefault(chunk => chunk.Tag == "ALPH");
        (PixelImage pixels, WebPCompression compression) = DecodeBitstream(file, chunks[imageIndex], alpha);
        if (pixels.Width != info.CanvasWidth || pixels.Height != info.CanvasHeight)
            throw new InvalidDataException($"The image is {pixels.Width}x{pixels.Height} but the VP8X canvas is {info.CanvasWidth}x{info.CanvasHeight}.");
        return new WebPImage(pixels, null, info, [], compression);
    }

    private static WebPImage ReadAnimation(byte[] file, List<Chunk> chunks, WebPInfo info)
    {
        Chunk animation = chunks.FirstOrDefault(chunk => chunk.Tag == "ANIM") ?? throw new InvalidDataException("An animated WebP has no ANIM chunk.");
        if (animation.Length < AnimationHeaderBytes) throw new InvalidDataException($"The ANIM chunk holds {animation.Length} bytes, not {AnimationHeaderBytes}.");
        uint background = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(animation.Start));
        int loopCount = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(animation.Start + 4));
        info = info with { BackgroundBgra = background };

        int width = info.CanvasWidth, height = info.CanvasHeight;
        var canvas = new byte[width * height * RgbaBytes];
        var frames = new List<AnimationFrame>();
        var controls = new List<WebPFrameControl>();
        WebPFrameControl? previous = null;
        bool previousWasKeyFrame = false;
        foreach (Chunk frameChunk in chunks.Where(chunk => chunk.Tag == "ANMF"))
        {
            int index = frames.Count;
            if (frameChunk.Length < FrameHeaderBytes) throw new InvalidDataException($"Frame {index} holds {frameChunk.Length} bytes, not even its {FrameHeaderBytes} byte header.");
            ReadOnlySpan<byte> header = file.AsSpan(frameChunk.Start, FrameHeaderBytes);
            int x = ReadUInt24(header) * 2, y = ReadUInt24(header[3..]) * 2;
            int frameWidth = ReadUInt24(header[6..]) + 1, frameHeight = ReadUInt24(header[9..]) + 1, duration = ReadUInt24(header[12..]);
            byte flags = header[15];
            if (x + frameWidth > width || y + frameHeight > height)
                throw new InvalidDataException($"Frame {index} is {frameWidth}x{frameHeight} at ({x}, {y}), outside the {width}x{height} canvas.");
            var frameData = ReadChunks(file, frameChunk.Start + FrameHeaderBytes, frameChunk.Start + frameChunk.Length);
            Chunk image = frameData.FirstOrDefault(chunk => chunk.Tag is "VP8 " or "VP8L") ?? throw new InvalidDataException($"Frame {index} holds no VP8 or VP8L chunk.");
            Chunk? alpha = frameData.FirstOrDefault(chunk => chunk.Tag == "ALPH");
            (PixelImage pixels, WebPCompression compression) = DecodeBitstream(file, image, alpha);
            if (pixels.Width != frameWidth || pixels.Height != frameHeight)
                throw new InvalidDataException($"Frame {index} says {frameWidth}x{frameHeight} but its image is {pixels.Width}x{pixels.Height}.");
            var control = new WebPFrameControl(x, y, frameWidth, frameHeight, duration, (flags & 2) == 0, (flags & 1) != 0, compression, alpha != null);

            bool keyFrame = IsKeyFrame(control, pixels.HasAlpha, previous, previousWasKeyFrame, width, height);
            if (previous is { DisposeToBackground: true }) ClearRectangle(canvas, width, previous);
            Composite(canvas, width, pixels, control, blend: control.Blend && !keyFrame, previous is { DisposeToBackground: true } ? previous : null);
            frames.Add(new AnimationFrame(new PixelImage(width, height, PixelLayout.Rgba, 8, (byte[])canvas.Clone()), FrameDelay.FromMilliseconds(duration)));
            controls.Add(control);
            previous = control;
            previousWasKeyFrame = keyFrame;
        }
        if (frames.Count == 0) throw new InvalidDataException("An animated WebP holds no frame.");
        return new WebPImage(null, new AnimatedImage(frames, loopCount, ImageFileFormat.WebP), info, controls, null);
    }

    /// <summary>libwebp's rule for a frame it decodes onto an already cleared canvas without blending.</summary>
    private static bool IsKeyFrame(WebPFrameControl control, bool hasAlpha, WebPFrameControl? previous, bool previousWasKeyFrame, int canvasWidth, int canvasHeight)
    {
        if (previous is null) return true;
        if ((!hasAlpha || !control.Blend) && IsFullFrame(control, canvasWidth, canvasHeight)) return true;
        return previous.DisposeToBackground && (IsFullFrame(previous, canvasWidth, canvasHeight) || previousWasKeyFrame);
    }

    private static bool IsFullFrame(WebPFrameControl control, int canvasWidth, int canvasHeight) => control.Width == canvasWidth && control.Height == canvasHeight;

    private static void ClearRectangle(byte[] canvas, int canvasWidth, WebPFrameControl control)
    {
        for (int row = 0; row < control.Height; row++) Array.Clear(canvas, ((control.Y + row) * canvasWidth + control.X) * RgbaBytes, control.Width * RgbaBytes);
    }

    /// <summary>The blend is libwebp's integer one on straight alpha, copying instead where libwebp does.</summary>
    private static void Composite(byte[] canvas, int canvasWidth, PixelImage frame, WebPFrameControl control, bool blend, WebPFrameControl? clearedRectangle)
    {
        byte[] source = frame.Layout == PixelLayout.Rgba ? frame.Samples : ToRgba(frame);
        for (int row = 0; row < control.Height; row++)
        {
            for (int column = 0; column < control.Width; column++)
            {
                int from = (row * control.Width + column) * RgbaBytes, to = ((control.Y + row) * canvasWidth + control.X + column) * RgbaBytes;
                if (!blend || InsideRectangle(clearedRectangle, control.X + column, control.Y + row))
                {
                    Buffer.BlockCopy(source, from, canvas, to, RgbaBytes);
                    continue;
                }
                BlendPixel(source, from, canvas, to);
            }
        }
    }

    private static bool InsideRectangle(WebPFrameControl? rectangle, int x, int y) =>
        rectangle is not null && x >= rectangle.X && x < rectangle.X + rectangle.Width && y >= rectangle.Y && y < rectangle.Y + rectangle.Height;

    private static void BlendPixel(byte[] source, int from, byte[] canvas, int to)
    {
        int sourceAlpha = source[from + 3];
        if (sourceAlpha == 255)
        {
            Buffer.BlockCopy(source, from, canvas, to, RgbaBytes);
            return;
        }
        if (sourceAlpha == 0) return;
        int destinationFactor = canvas[to + 3] * (256 - sourceAlpha) >> 8;
        int blendedAlpha = sourceAlpha + destinationFactor;
        int scale = (1 << 24) / blendedAlpha;
        for (int channel = 0; channel < 3; channel++)
            canvas[to + channel] = (byte)((source[from + channel] * sourceAlpha + canvas[to + channel] * destinationFactor) * scale >> 24);
        canvas[to + 3] = (byte)blendedAlpha;
    }

    private static byte[] ToRgba(PixelImage image)
    {
        var rgba = new byte[image.Width * image.Height * RgbaBytes];
        for (int pixel = 0; pixel < image.Width * image.Height; pixel++)
        {
            Buffer.BlockCopy(image.Samples, pixel * 3, rgba, pixel * RgbaBytes, 3);
            rgba[pixel * RgbaBytes + 3] = 255;
        }
        return rgba;
    }

    /// <summary>Decodes one VP8 or VP8L chunk, with the ALPH chunk that goes with a lossy one.</summary>
    private static (PixelImage Pixels, WebPCompression Compression) DecodeBitstream(byte[] file, Chunk image, Chunk? alpha)
    {
        if (image.Tag == "VP8L")
        {
            (uint[] argb, int width, int height, bool alphaHint) = DecodeLossless(file, image.Start, image.Length);
            return (ArgbToPixels(argb, width, height, alphaHint), WebPCompression.Lossless);
        }
        return (DecodeLossy(file, image.Start, image.Length, alpha), WebPCompression.Lossy);
    }

    private static PixelImage ArgbToPixels(uint[] argb, int width, int height, bool alphaHint)
    {
        bool keepAlpha = alphaHint || argb.Any(pixel => pixel >> 24 != 0xFF);
        int channels = keepAlpha ? 4 : 3;
        var samples = new byte[width * height * channels];
        for (int index = 0; index < argb.Length; index++)
        {
            uint pixel = argb[index];
            samples[index * channels] = (byte)(pixel >> 16);
            samples[index * channels + 1] = (byte)(pixel >> 8);
            samples[index * channels + 2] = (byte)pixel;
            if (keepAlpha) samples[index * channels + 3] = (byte)(pixel >> 24);
        }
        return new PixelImage(width, height, keepAlpha ? PixelLayout.Rgba : PixelLayout.Rgb, 8, samples);
    }

    /// <summary>Applies the ALPH filter, a prediction from the pixels already restored.</summary>
    private static void UnfilterAlpha(byte[] plane, int width, int height, int filter)
    {
        if (filter == 0) return;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int index = y * width + x;
                int predicted;
                if (y == 0) predicted = x == 0 ? 0 : plane[index - 1];
                else if (x == 0) predicted = plane[index - width];
                else
                {
                    int left = plane[index - 1], top = plane[index - width];
                    predicted = filter switch
                    {
                        1 => left,
                        2 => top,
                        _ => Math.Clamp(left + top - plane[index - width - 1], 0, 255),
                    };
                }
                plane[index] = (byte)(plane[index] + predicted);
            }
        }
    }

    /// <summary>Reads an ALPH chunk into one alpha byte per pixel.</summary>
    private static byte[] DecodeAlphaPlane(byte[] file, Chunk alpha, int width, int height)
    {
        if (alpha.Length < 1) throw new InvalidDataException("The ALPH chunk is empty.");
        byte header = file[alpha.Start];
        int compression = header & 3, filter = header >> 2 & 3;
        var plane = new byte[width * height];
        if (compression == 0)
        {
            if (alpha.Length - 1 < plane.Length) throw new InvalidDataException($"The ALPH chunk holds {alpha.Length - 1} alpha bytes for {plane.Length} pixels.");
            Buffer.BlockCopy(file, alpha.Start + 1, plane, 0, plane.Length);
        }
        else if (compression == 1)
        {
            uint[] argb = DecodeLosslessImage(new LosslessBits(file, alpha.Start + 1, alpha.Start + alpha.Length), width, height);
            for (int index = 0; index < plane.Length; index++) plane[index] = (byte)(argb[index] >> 8);
        }
        else throw new InvalidDataException($"The ALPH chunk uses compression method {compression}.");
        UnfilterAlpha(plane, width, height, filter);
        return plane;
    }
}
