using System.Buffers.Binary;

namespace Resonite.Assets.Textures;

public enum ApngDispose : byte
{
    None = 0,
    Background = 1,
    Previous = 2,
}

public enum ApngBlend : byte
{
    Source = 0,
    Over = 1,
}

/// <summary>One fcTL as stored, so a zero delay denominator is still 0 here.</summary>
public sealed record ApngFrameControl(
    int X, int Y, int Width, int Height, ushort DelayNumerator, ushort DelayDenominator, ApngDispose Dispose, ApngBlend Blend);

public sealed record ApngImage(AnimatedImage Animation, PngInfo Info, IReadOnlyList<ApngFrameControl> Controls, int DeclaredPlays);

public static partial class PngFormat
{
    private const int AnimationControlBytes = 8;
    private const int FrameControlBytes = 26;
    private const int SequenceNumberBytes = 4;
    private const int ImplicitDelayDenominator = 100;

    public static bool IsAnimated(byte[] file)
    {
        if (!IsPng(file)) return false;
        return ParseChunks(file).AnimationChunks.Any(chunk => chunk.Type == ActlType && !chunk.AfterImageData);
    }

    public static ApngImage ReadAnimated(string path) => ReadAnimated(File.ReadAllBytes(path));

    /// <summary>Every frame is the full canvas at the file's bit depth, as RGBA.</summary>
    public static ApngImage ReadAnimated(byte[] file)
    {
        ParsedPng parsed = ParseChunks(file);
        string? damagedAnimation = parsed.Info.DamagedChunks.FirstOrDefault(name => name is "acTL" or "fcTL" or "fdAT");
        if (damagedAnimation != null)
            throw new InvalidDataException($"The animation chunk {damagedAnimation} fails its CRC, so the frames cannot be trusted.");
        List<AnimationChunk> chunks = parsed.AnimationChunks;
        var controls = chunks.Where(chunk => chunk.Type == ActlType).ToList();
        if (controls.Count == 0 || controls[0].AfterImageData)
            throw new InvalidDataException("The file has no acTL chunk before its image data, so it is a still PNG; read it with PngFormat.Read.");
        if (controls.Count > 1) throw new InvalidDataException("The file has a second acTL chunk.");
        ReadOnlySpan<byte> control = Data(file, controls[0]);
        if (control.Length != AnimationControlBytes) throw new InvalidDataException($"acTL holds {control.Length} bytes, not {AnimationControlBytes}.");
        uint declaredFrames = BinaryPrimitives.ReadUInt32BigEndian(control);
        uint declaredPlays = BinaryPrimitives.ReadUInt32BigEndian(control[4..]);
        if (declaredFrames == 0) throw new InvalidDataException("acTL declares 0 frames.");
        if (declaredPlays > int.MaxValue) throw new InvalidDataException($"acTL declares {declaredPlays} plays.");

        Header header = parsed.Header;
        var frames = new List<(ApngFrameControl Control, List<(int Offset, int Length)> Data)>();
        bool defaultImageIsFrame = false;
        uint expectedSequence = 0;
        foreach (AnimationChunk chunk in chunks)
        {
            if (chunk.Type == ActlType) continue;
            ReadOnlySpan<byte> data = Data(file, chunk);
            string name = ChunkName(chunk.Type);
            if (data.Length < SequenceNumberBytes) throw new InvalidDataException($"{name} holds {data.Length} bytes, too few for its sequence number.");
            uint sequence = BinaryPrimitives.ReadUInt32BigEndian(data);
            if (sequence != expectedSequence)
                throw new InvalidDataException($"{name} has sequence number {sequence} where {expectedSequence} comes next.");
            expectedSequence++;
            if (chunk.Type == FctlType)
            {
                ApngFrameControl frameControl = ParseFrameControl(data, header, frames.Count);
                if (!chunk.AfterImageData)
                {
                    if (frames.Count != 0) throw new InvalidDataException("Two fcTL chunks come before the image data.");
                    if (frameControl.X != 0 || frameControl.Y != 0 || frameControl.Width != header.Width || frameControl.Height != header.Height)
                        throw new InvalidDataException(
                            $"The fcTL of the default image gives {frameControl.Width}x{frameControl.Height} at ({frameControl.X}, {frameControl.Y}); it must cover the whole {header.Width}x{header.Height} image.");
                    defaultImageIsFrame = true;
                    frames.Add((frameControl, parsed.ImageData));
                }
                else
                {
                    frames.Add((frameControl, []));
                }
            }
            else
            {
                if (!chunk.AfterImageData) throw new InvalidDataException("An fdAT chunk comes before the image data.");
                if (frames.Count == 0) throw new InvalidDataException("An fdAT chunk comes before any fcTL.");
                if (defaultImageIsFrame && frames.Count == 1) throw new InvalidDataException("An fdAT chunk adds to the default image, which IDAT already holds.");
                frames[^1].Data.Add((chunk.DataStart + SequenceNumberBytes, chunk.Length - SequenceNumberBytes));
            }
        }
        if (frames.Count != declaredFrames) throw new InvalidDataException($"acTL declares {declaredFrames} frames; the file has {frames.Count}.");
        for (int index = 0; index < frames.Count; index++)
        {
            if (frames[index].Data.Count == 0) throw new InvalidDataException($"Frame {index} has no image data.");
        }

        var canvas = new Canvas(header.Width, header.Height, header.BitDepth == 16 ? 16 : 8);
        var animationFrames = new List<AnimationFrame>(frames.Count);
        for (int index = 0; index < frames.Count; index++)
        {
            var (frameControl, data) = frames[index];
            Header frameHeader = header with { Width = frameControl.Width, Height = frameControl.Height };
            PixelImage decoded = Reconstruct(frameHeader, file, data, parsed.Palette, parsed.PaletteAlpha);
            PixelImage frame = new PngImage(decoded, parsed.Info).WithTransparentColourAsAlpha().ToRgba();
            // Previous on frame 0 restores a transparent canvas, which is what Background does.
            byte[]? before = frameControl.Dispose == ApngDispose.Previous ? canvas.CopyRegion(frameControl) : null;
            canvas.Draw(frame, frameControl);
            animationFrames.Add(new AnimationFrame(canvas.Snapshot(), Delay(frameControl)));
            if (frameControl.Dispose == ApngDispose.Background) canvas.Clear(frameControl);
            else if (before != null) canvas.Restore(frameControl, before);
        }

        PixelImage? fallback = defaultImageIsFrame
            ? null
            : Reconstruct(header, file, parsed.ImageData, parsed.Palette, parsed.PaletteAlpha);
        var animation = new AnimatedImage(animationFrames, (int)declaredPlays, ImageFileFormat.Png, fallback);
        return new ApngImage(animation, parsed.Info, frames.Select(frame => frame.Control).ToList(), (int)declaredPlays);
    }

    private static ReadOnlySpan<byte> Data(byte[] file, AnimationChunk chunk) => file.AsSpan(chunk.DataStart, chunk.Length);

    private static FrameDelay Delay(ApngFrameControl control) =>
        new(control.DelayNumerator, control.DelayDenominator == 0 ? ImplicitDelayDenominator : control.DelayDenominator);

    private static ApngFrameControl ParseFrameControl(ReadOnlySpan<byte> data, Header header, int index)
    {
        if (data.Length != FrameControlBytes) throw new InvalidDataException($"The fcTL of frame {index} holds {data.Length} bytes, not {FrameControlBytes}.");
        uint width = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        uint x = BinaryPrimitives.ReadUInt32BigEndian(data[12..]);
        uint y = BinaryPrimitives.ReadUInt32BigEndian(data[16..]);
        if (width == 0 || height == 0 || (ulong)x + width > (ulong)header.Width || (ulong)y + height > (ulong)header.Height)
            throw new InvalidDataException($"Frame {index} is {width}x{height} at ({x}, {y}), outside the {header.Width}x{header.Height} image.");
        byte dispose = data[24], blend = data[25];
        if (dispose > (byte)ApngDispose.Previous) throw new InvalidDataException($"Frame {index} has dispose operation {dispose}; APNG defines 0 to 2.");
        if (blend > (byte)ApngBlend.Over) throw new InvalidDataException($"Frame {index} has blend operation {blend}; APNG defines 0 and 1.");
        return new ApngFrameControl(
            (int)x, (int)y, (int)width, (int)height,
            BinaryPrimitives.ReadUInt16BigEndian(data[20..]), BinaryPrimitives.ReadUInt16BigEndian(data[22..]),
            (ApngDispose)dispose, (ApngBlend)blend);
    }

    /// <summary>The output buffer, transparent black until the first frame is drawn.</summary>
    private sealed class Canvas(int width, int height, int bitDepth)
    {
        private readonly PixelImage _image = new(width, height, PixelLayout.Rgba, bitDepth);
        private int PixelBytes => 4 * _image.BytesPerSample;

        public PixelImage Snapshot() => new(width, height, PixelLayout.Rgba, bitDepth, (byte[])_image.Samples.Clone());

        public byte[] CopyRegion(ApngFrameControl region)
        {
            int rowBytes = region.Width * PixelBytes;
            var copy = new byte[rowBytes * region.Height];
            for (int row = 0; row < region.Height; row++)
                Array.Copy(_image.Samples, Offset(region.X, region.Y + row), copy, row * rowBytes, rowBytes);
            return copy;
        }

        public void Restore(ApngFrameControl region, byte[] copy)
        {
            int rowBytes = region.Width * PixelBytes;
            for (int row = 0; row < region.Height; row++)
                Array.Copy(copy, row * rowBytes, _image.Samples, Offset(region.X, region.Y + row), rowBytes);
        }

        public void Clear(ApngFrameControl region)
        {
            int rowBytes = region.Width * PixelBytes;
            for (int row = 0; row < region.Height; row++) Array.Clear(_image.Samples, Offset(region.X, region.Y + row), rowBytes);
        }

        public void Draw(PixelImage frame, ApngFrameControl region)
        {
            int rowBytes = region.Width * PixelBytes;
            if (region.Blend == ApngBlend.Source)
            {
                for (int row = 0; row < region.Height; row++)
                    Array.Copy(frame.Samples, row * rowBytes, _image.Samples, Offset(region.X, region.Y + row), rowBytes);
                return;
            }
            long max = _image.MaxSample;
            Span<long> source = stackalloc long[4];
            Span<long> target = stackalloc long[4];
            for (int row = 0; row < region.Height; row++)
            {
                for (int column = 0; column < region.Width; column++)
                {
                    int from = (row * region.Width + column) * PixelBytes;
                    int to = Offset(region.X + column, region.Y + row);
                    for (int channel = 0; channel < 4; channel++)
                    {
                        source[channel] = ReadSample(frame.Samples, from, channel);
                        target[channel] = ReadSample(_image.Samples, to, channel);
                    }
                    long sourceAlpha = source[3];
                    if (sourceAlpha == 0) continue;
                    if (sourceAlpha == max)
                    {
                        Array.Copy(frame.Samples, from, _image.Samples, to, PixelBytes);
                        continue;
                    }
                    // Scaling by max squared keeps the blend in integers so it rounds to nearest only once.
                    long targetWeight = target[3] * (max - sourceAlpha);
                    long alphaScaled = sourceAlpha * max + targetWeight;
                    for (int channel = 0; channel < 3; channel++)
                    {
                        long numerator = source[channel] * sourceAlpha * max + target[channel] * targetWeight;
                        WriteSample(_image.Samples, to, channel, (int)((2 * numerator + alphaScaled) / (2 * alphaScaled)));
                    }
                    WriteSample(_image.Samples, to, 3, (int)((2 * alphaScaled + max) / (2 * max)));
                }
            }
        }

        private int Offset(int x, int y) => (y * width + x) * PixelBytes;

        private long ReadSample(byte[] samples, int pixel, int channel) => bitDepth == 8
            ? samples[pixel + channel]
            : samples[pixel + channel * 2] << 8 | samples[pixel + channel * 2 + 1];

        private void WriteSample(byte[] samples, int pixel, int channel, int value)
        {
            if (bitDepth == 8)
            {
                samples[pixel + channel] = (byte)value;
                return;
            }
            samples[pixel + channel * 2] = (byte)(value >> 8);
            samples[pixel + channel * 2 + 1] = (byte)value;
        }
    }
}
