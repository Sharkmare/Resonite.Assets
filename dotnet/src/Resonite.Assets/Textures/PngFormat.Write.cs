using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Resonite.Assets.Binary;

namespace Resonite.Assets.Textures;

public enum PngFilterChoice
{
    /// <summary>Smallest sum of signed-byte magnitudes per row, as the specification recommends and libpng does.</summary>
    Adaptive = -1,
    None = 0,
    Sub = 1,
    Up = 2,
    Average = 3,
    Paeth = 4,
}

public sealed class PngWriteOptions
{
    public PngFilterChoice Filter { get; init; } = PngFilterChoice.Adaptive;
    /// <summary>How hard deflate works, every level being lossless.</summary>
    public CompressionLevel Compression { get; init; } = CompressionLevel.Optimal;
    /// <summary>Adam7 writes seven passes so a viewer can show a coarse image early, at the cost of a larger file.</summary>
    public bool Interlaced { get; init; }
    /// <summary>A tRNS colour is written only for a gray or RGB image at the depth it was read at.</summary>
    public PngInfo? Metadata { get; init; }
}

public static partial class PngFormat
{
    private const int IdatChunkBytes = 1 << 18;
    private const int FilterCount = 5;

    public static void Write(string path, PixelImage image, PngWriteOptions? options = null) =>
        File.WriteAllBytes(path, Write(image, options));

    /// <summary>Lossless: nothing is palettised or reduced in depth.</summary>
    public static byte[] Write(PixelImage image, PngWriteOptions? options = null)
    {
        options ??= new PngWriteOptions();
        if (!Enum.IsDefined(options.Filter)) throw new ArgumentOutOfRangeException(nameof(options), options.Filter, "Unknown filter choice.");
        PngColourType colourType = image.Layout switch
        {
            PixelLayout.Gray => PngColourType.Gray,
            PixelLayout.GrayAlpha => PngColourType.GrayAlpha,
            PixelLayout.Rgb => PngColourType.Rgb,
            _ => PngColourType.Rgba,
        };
        using var output = new MemoryStream();
        output.Write(Signature);

        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)image.Width);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)image.Height);
        header[8] = (byte)image.BitDepth;
        header[9] = (byte)colourType;
        header[12] = options.Interlaced ? (byte)1 : (byte)0;
        WriteChunk(output, IhdrType, header);

        if (options.Metadata is { } metadata)
        {
            if (metadata.IccProfile is { } profile) WriteChunk(output, IccpType, IccChunk(metadata.IccProfileName ?? "ICC profile", profile, options.Compression));
            if (metadata.SrgbIntent is { } intent) WriteChunk(output, SrgbType, [intent]);
            if (metadata.Gamma is { } gamma)
            {
                Span<byte> value = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(value, gamma);
                WriteChunk(output, GamaType, value);
            }
            if (metadata.TransparentColour is { } key && metadata.BitDepth == image.BitDepth && key.Length == image.Channels &&
                image.Layout is PixelLayout.Gray or PixelLayout.Rgb)
            {
                var value = new byte[key.Length * 2];
                for (int sample = 0; sample < key.Length; sample++) BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(sample * 2), key[sample]);
                WriteChunk(output, TrnsType, value);
            }
        }

        byte[] compressed = Deflate(image, options);
        for (int start = 0; start < compressed.Length; start += IdatChunkBytes)
            WriteChunk(output, IdatType, compressed.AsSpan(start, Math.Min(IdatChunkBytes, compressed.Length - start)));
        WriteChunk(output, IendType, []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, uint type, ReadOnlySpan<byte> data)
    {
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(field, (uint)data.Length);
        output.Write(field);
        BinaryPrimitives.WriteUInt32BigEndian(field, type);
        output.Write(field);
        output.Write(data);
        uint crc = Crc32.Append(Crc32.Compute(field), data);
        BinaryPrimitives.WriteUInt32BigEndian(field, crc);
        output.Write(field);
    }

    private static byte[] IccChunk(string name, byte[] profile, CompressionLevel level)
    {
        byte[] nameBytes = Encoding.Latin1.GetBytes(name);
        if (nameBytes.Length is < 1 or > MaxIccNameBytes) throw new ArgumentException($"An ICC profile name is 1 to 79 bytes, got {nameBytes.Length}.", nameof(name));
        using var chunk = new MemoryStream();
        chunk.Write(nameBytes);
        chunk.WriteByte(0);
        chunk.WriteByte(0);
        using (var zlib = new ZLibStream(chunk, level, leaveOpen: true)) zlib.Write(profile);
        return chunk.ToArray();
    }

    private static byte[] Deflate(PixelImage image, PngWriteOptions options)
    {
        int step = image.Channels * image.BytesPerSample;
        var candidates = new byte[FilterCount][];
        for (int filter = 0; filter < FilterCount; filter++) candidates[filter] = new byte[1 + image.Stride];
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, options.Compression, leaveOpen: true))
        {
            if (!options.Interlaced)
            {
                WriteRows(zlib, image.Samples, image.Width, image.Height, step, options.Filter, candidates);
            }
            else
            {
                var header = new Header(image.Width, image.Height, image.BitDepth, PngColourType.Gray, true);
                foreach (var (width, height, pass) in Passes(header))
                {
                    var (startX, startY, stepX, stepY) = Adam7[pass];
                    var passSamples = new byte[width * height * step];
                    for (int row = 0; row < height; row++)
                    {
                        int sourceRow = (startY + row * stepY) * image.Stride;
                        for (int column = 0; column < width; column++)
                            image.Samples.AsSpan(sourceRow + (startX + column * stepX) * step, step).CopyTo(passSamples.AsSpan((row * width + column) * step, step));
                    }
                    WriteRows(zlib, passSamples, width, height, step, options.Filter, candidates);
                }
            }
        }
        return compressed.ToArray();
    }

    private static void WriteRows(Stream zlib, byte[] samples, int width, int height, int step, PngFilterChoice choice, byte[][] candidates)
    {
        int stride = width * step;
        for (int row = 0; row < height; row++)
        {
            ReadOnlySpan<byte> current = samples.AsSpan(row * stride, stride);
            ReadOnlySpan<byte> prior = row == 0 ? default : samples.AsSpan((row - 1) * stride, stride);
            byte[] chosen;
            if (choice == PngFilterChoice.Adaptive)
            {
                chosen = candidates[0];
                long best = long.MaxValue;
                for (int filter = 0; filter < FilterCount; filter++)
                {
                    byte[] candidate = candidates[filter];
                    ApplyFilter(filter, current, prior, step, candidate.AsSpan(1, stride));
                    candidate[0] = (byte)filter;
                    long cost = SignedMagnitude(candidate.AsSpan(1, stride));
                    if (cost < best)
                    {
                        best = cost;
                        chosen = candidate;
                    }
                }
            }
            else
            {
                int filter = (int)choice;
                chosen = candidates[filter];
                ApplyFilter(filter, current, prior, step, chosen.AsSpan(1, stride));
                chosen[0] = (byte)filter;
            }
            zlib.Write(chosen, 0, 1 + stride);
        }
    }

    private static long SignedMagnitude(ReadOnlySpan<byte> filtered)
    {
        long sum = 0;
        foreach (byte value in filtered) sum += value < 128 ? value : 256 - value;
        return sum;
    }

    /// <summary>The forward filters, each byte minus its prediction modulo 256, a missing row above read as zeros.</summary>
    private static void ApplyFilter(int filter, ReadOnlySpan<byte> current, ReadOnlySpan<byte> prior, int step, Span<byte> target)
    {
        int length = current.Length;
        bool hasPrior = !prior.IsEmpty;
        switch (filter)
        {
            case 0:
                current.CopyTo(target);
                return;
            case 1:
                for (int index = 0; index < length; index++) target[index] = (byte)(current[index] - (index >= step ? current[index - step] : 0));
                return;
            case 2:
                for (int index = 0; index < length; index++) target[index] = (byte)(current[index] - (hasPrior ? prior[index] : 0));
                return;
            case 3:
                for (int index = 0; index < length; index++)
                {
                    int left = index >= step ? current[index - step] : 0;
                    int above = hasPrior ? prior[index] : 0;
                    target[index] = (byte)(current[index] - ((left + above) >> 1));
                }
                return;
            default:
                for (int index = 0; index < length; index++)
                {
                    int left = index >= step ? current[index - step] : 0;
                    int above = hasPrior ? prior[index] : 0;
                    int upperLeft = hasPrior && index >= step ? prior[index - step] : 0;
                    target[index] = (byte)(current[index] - Paeth(left, above, upperLeft));
                }
                return;
        }
    }
}
