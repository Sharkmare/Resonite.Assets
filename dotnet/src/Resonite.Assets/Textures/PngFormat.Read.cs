using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;
using System.IO.Compression;
using System.Text;
using Resonite.Assets.Binary;

namespace Resonite.Assets.Textures;

public static partial class PngFormat
{
    public static PngImage Read(string path) => Read(File.ReadAllBytes(path));

    /// <summary>Like libpng, a damaged ancillary chunk is dropped and named in DamagedChunks, other damage refuses.</summary>
    public static PngImage Read(byte[] file)
    {
        ParsedPng parsed = ParseChunks(file);
        return new PngImage(Reconstruct(parsed.Header, file, parsed.ImageData, parsed.Palette, parsed.PaletteAlpha), parsed.Info);
    }

    /// <summary>Everything both readers need from one pass over the chunks, image data left compressed.</summary>
    private sealed record ParsedPng(
        Header Header, PngInfo Info, byte[] Palette, byte[]? PaletteAlpha,
        List<(int Offset, int Length)> ImageData, List<AnimationChunk> AnimationChunks);

    /// <summary>An animation chunk where it lies in the file, left for the animated reader to interpret.</summary>
    private readonly record struct AnimationChunk(uint Type, int DataStart, int Length, bool AfterImageData);

    private static ParsedPng ParseChunks(byte[] file)
    {
        ReadOnlySpan<byte> bytes = file;
        if (!bytes.StartsWith(Signature)) throw new InvalidDataException("Not a PNG file: the 8-byte signature does not match.");
        var header = default(Header);
        bool headerSeen = false, paletteSeen = false, idatSeen = false, idatEnded = false, endSeen = false;
        byte[] palette = [];
        byte[]? paletteAlpha = null;
        ushort[]? transparentColour = null;
        uint? gamma = null;
        byte? srgbIntent = null;
        string? iccName = null;
        byte[]? iccProfile = null;
        var skipped = new List<string>();
        var damaged = new List<string>();
        var idatRanges = new List<(int Offset, int Length)>();
        var animationChunks = new List<AnimationChunk>();

        int position = Signature.Length;
        while (!endSeen)
        {
            if (bytes.Length - position < ChunkHeaderBytes + ChunkCrcBytes)
                throw new InvalidDataException($"The file ends at byte {bytes.Length} inside a chunk header; the IEND chunk is missing.");
            uint length = BinaryPrimitives.ReadUInt32BigEndian(bytes[position..]);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(bytes[(position + 4)..]);
            string name = ChunkName(type);
            if (length > MaxChunkLength) throw new InvalidDataException($"Chunk {name} at byte {position} claims {length} bytes, over the 2^31-1 limit.");
            int dataStart = position + ChunkHeaderBytes;
            if ((long)bytes.Length - dataStart < (long)length + ChunkCrcBytes)
                throw new InvalidDataException($"Chunk {name} at byte {position} claims {length} bytes, past the end of the file.");
            ReadOnlySpan<byte> data = bytes.Slice(dataStart, (int)length);
            uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(bytes[(dataStart + (int)length)..]);
            uint actualCrc = Crc32.Compute(bytes.Slice(position + 4, 4 + (int)length));
            int chunkStart = position;
            position = dataStart + (int)length + ChunkCrcBytes;
            if (storedCrc != actualCrc)
            {
                // libpng's default: a damaged ancillary chunk is dropped and the image kept, a critical one refuses.
                if (headerSeen && !IsCritical(type))
                {
                    damaged.Add(name);
                    continue;
                }
                throw new InvalidDataException($"Chunk {name} at byte {chunkStart} fails its CRC: stored {storedCrc:X8}, computed {actualCrc:X8}.");
            }

            if (!headerSeen && type != IhdrType) throw new InvalidDataException($"The first chunk is {name}; a PNG starts with IHDR.");
            if (idatSeen && type != IdatType) idatEnded = true;

            if (type == IhdrType)
            {
                if (headerSeen) throw new InvalidDataException("The file has a second IHDR chunk.");
                header = ParseHeader(data);
                headerSeen = true;
            }
            else if (type == PlteType)
            {
                if (paletteSeen) throw new InvalidDataException("The file has a second PLTE chunk.");
                if (idatSeen) throw new InvalidDataException("PLTE comes after IDAT.");
                if (header.ColourType is PngColourType.Gray or PngColourType.GrayAlpha)
                    throw new InvalidDataException($"A {header.ColourType} image cannot have a PLTE chunk.");
                int entries = data.Length / 3;
                if (data.Length % 3 != 0 || entries < 1 || entries > 256)
                    throw new InvalidDataException($"PLTE holds {data.Length} bytes; it needs 1 to 256 RGB entries.");
                if (header.ColourType == PngColourType.Palette && entries > 1 << header.BitDepth)
                    throw new InvalidDataException($"PLTE holds {entries} entries, more than {header.BitDepth}-bit indices reach.");
                palette = data.ToArray();
                paletteSeen = true;
            }
            else if (type == IdatType)
            {
                if (idatEnded) throw new InvalidDataException("The IDAT chunks are not consecutive.");
                if (header.ColourType == PngColourType.Palette && !paletteSeen)
                    throw new InvalidDataException("A palette image has IDAT before its PLTE chunk.");
                idatSeen = true;
                idatRanges.Add((dataStart, (int)length));
            }
            else if (type == IendType)
            {
                endSeen = true;
            }
            else if (type == CgbiType)
            {
                throw new NotSupportedException("The file has a CgBI chunk: it is Apple's iPhone-optimised PNG variant (raw deflate, BGRA, premultiplied alpha), which is not PNG.");
            }
            else if (type == ActlType || type == FctlType || type == FdatType)
            {
                skipped.Add(name);
                animationChunks.Add(new AnimationChunk(type, dataStart, (int)length, idatSeen));
            }
            else if (IsCritical(type))
            {
                throw new NotSupportedException($"The file has the critical chunk {name}, which this reader does not know.");
            }
            else if (idatSeen && (type == TrnsType || type == GamaType || type == SrgbType || type == IccpType))
            {
                // The specification puts these before IDAT, so one after it does not describe the image.
                skipped.Add(name);
            }
            else if (type == TrnsType)
            {
                if (paletteAlpha != null || transparentColour != null) throw new InvalidDataException("The file has a second tRNS chunk.");
                switch (header.ColourType)
                {
                    case PngColourType.Palette:
                        if (!paletteSeen) throw new InvalidDataException("tRNS comes before PLTE.");
                        if (data.Length > palette.Length / 3)
                            throw new InvalidDataException($"tRNS holds {data.Length} alpha values for a {palette.Length / 3}-entry palette.");
                        paletteAlpha = data.ToArray();
                        break;
                    case PngColourType.Gray:
                    case PngColourType.Rgb:
                        int samples = header.ColourType == PngColourType.Gray ? 1 : 3;
                        if (data.Length != samples * 2) throw new InvalidDataException($"tRNS on a {header.ColourType} image holds {samples * 2} bytes, not {data.Length}.");
                        transparentColour = new ushort[samples];
                        for (int sample = 0; sample < samples; sample++)
                        {
                            transparentColour[sample] = BinaryPrimitives.ReadUInt16BigEndian(data[(sample * 2)..]);
                            if (transparentColour[sample] >= 1 << header.BitDepth)
                                throw new InvalidDataException($"tRNS colour sample {transparentColour[sample]} does not fit {header.BitDepth} bits.");
                        }
                        break;
                    default:
                        throw new InvalidDataException($"A {header.ColourType} image already has alpha and cannot have tRNS.");
                }
            }
            else if (type == GamaType)
            {
                if (data.Length != 4) throw new InvalidDataException($"gAMA holds {data.Length} bytes, not 4.");
                gamma = BinaryPrimitives.ReadUInt32BigEndian(data);
            }
            else if (type == SrgbType)
            {
                if (data.Length != 1) throw new InvalidDataException($"sRGB holds {data.Length} bytes, not 1.");
                srgbIntent = data[0];
            }
            else if (type == IccpType)
            {
                (iccName, iccProfile) = ParseIcc(data);
            }
            else
            {
                skipped.Add(name);
            }
        }

        if (!idatSeen) throw new InvalidDataException("The file has no IDAT chunk.");
        if (header.ColourType == PngColourType.Palette && !paletteSeen) throw new InvalidDataException("A palette image has no PLTE chunk.");

        var info = new PngInfo
        {
            ColourType = header.ColourType,
            BitDepth = header.BitDepth,
            Interlaced = header.Interlaced,
            Gamma = gamma,
            SrgbIntent = srgbIntent,
            IccProfileName = iccName,
            IccProfile = iccProfile,
            TransparentColour = transparentColour,
            PaletteSize = palette.Length / 3,
            SkippedChunks = skipped,
            DamagedChunks = damaged,
        };
        return new ParsedPng(header, info, palette, paletteAlpha, idatRanges, animationChunks);
    }

    private readonly record struct Header(int Width, int Height, int BitDepth, PngColourType ColourType, bool Interlaced)
    {
        public int Channels => ChannelsOf(ColourType);
        public int BitsPerPixel => Channels * BitDepth;
        /// <summary>The byte distance the filters compare across: one pixel, or one byte below 8 bits a pixel.</summary>
        public int FilterStep => Math.Max(1, BitsPerPixel / 8);
        public int RowBytes(int width) => (int)(((long)width * BitsPerPixel + 7) / 8);
    }

    private static Header ParseHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length != 13) throw new InvalidDataException($"IHDR holds {data.Length} bytes, not 13.");
        uint width = BinaryPrimitives.ReadUInt32BigEndian(data);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        int bitDepth = data[8];
        byte colourType = data[9];
        if (width == 0 || height == 0 || width > int.MaxValue || height > int.MaxValue)
            throw new InvalidDataException($"IHDR gives the size {width}x{height}; each side is 1 to 2^31-1.");
        if (!Enum.IsDefined((PngColourType)colourType)) throw new InvalidDataException($"IHDR gives colour type {colourType}, which PNG does not define.");
        var type = (PngColourType)colourType;
        if (!AllowsDepth(type, bitDepth)) throw new InvalidDataException($"IHDR gives bit depth {bitDepth}, which colour type {type} does not allow.");
        if (data[10] != 0) throw new InvalidDataException($"IHDR gives compression method {data[10]}; PNG defines only 0.");
        if (data[11] != 0) throw new InvalidDataException($"IHDR gives filter method {data[11]}; PNG defines only 0.");
        if (data[12] > 1) throw new InvalidDataException($"IHDR gives interlace method {data[12]}; PNG defines 0 and 1.");
        var header = new Header((int)width, (int)height, bitDepth, type, data[12] == 1);
        int outputChannels = type == PngColourType.Palette ? 4 : ChannelsOf(type);
        long outputBytes = (long)width * height * outputChannels * (bitDepth == 16 ? 2 : 1);
        if (outputBytes > Array.MaxLength) throw new InvalidDataException($"A {width}x{height} image does not fit in one array.");
        return header;
    }

    private static (string Name, byte[] Profile) ParseIcc(ReadOnlySpan<byte> data)
    {
        int terminator = data.IndexOf((byte)0);
        if (terminator < 1 || terminator > MaxIccNameBytes) throw new InvalidDataException("iCCP has no profile name of 1 to 79 bytes.");
        if (terminator + 2 > data.Length) throw new InvalidDataException("iCCP ends after its name.");
        if (data[terminator + 1] != 0) throw new InvalidDataException($"iCCP gives compression method {data[terminator + 1]}; PNG defines only 0.");
        string name = Encoding.Latin1.GetString(data[..terminator]);
        using var input = new MemoryStream(data[(terminator + 2)..].ToArray());
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var profile = new MemoryStream();
        zlib.CopyTo(profile);
        return (name, profile.ToArray());
    }

    private static IEnumerable<(int Width, int Height, int Pass)> Passes(Header header)
    {
        if (!header.Interlaced)
        {
            yield return (header.Width, header.Height, -1);
            yield break;
        }
        for (int pass = 0; pass < Adam7.Length; pass++)
        {
            var (x, y, stepX, stepY) = Adam7[pass];
            int width = (header.Width - x + stepX - 1) / stepX;
            int height = (header.Height - y + stepY - 1) / stepY;
            if (width > 0 && height > 0) yield return (width, height, pass);
        }
    }

    private static long RawSize(Header header)
    {
        long total = 0;
        foreach (var (width, height, _) in Passes(header)) total += (long)height * (1 + header.RowBytes(width));
        return total;
    }

    /// <summary>Reads to the zlib stream's end so its Adler-32 is checked, ignoring trailing data as libpng does.</summary>
    private static PixelImage Reconstruct(Header header, byte[] file, List<(int Offset, int Length)> ranges, byte[] palette, byte[]? paletteAlpha)
    {
        PixelLayout layout = header.ColourType switch
        {
            PngColourType.Gray => PixelLayout.Gray,
            PngColourType.GrayAlpha => PixelLayout.GrayAlpha,
            PngColourType.Rgb => PixelLayout.Rgb,
            PngColourType.Rgba => PixelLayout.Rgba,
            _ => paletteAlpha != null ? PixelLayout.Rgba : PixelLayout.Rgb,
        };
        var image = new PixelImage(header.Width, header.Height, layout, header.BitDepth == 16 ? 16 : 8);
        int pixelBytes = image.Channels * image.BytesPerSample;
        byte[] paletteTable = header.ColourType == PngColourType.Palette ? PaletteTable(palette, paletteAlpha, pixelBytes) : [];
        int paletteEntries = palette.Length / 3;
        int filterStep = header.FilterStep;
        byte[] samples = image.Samples;
        int stride = image.Stride;

        using var input = new ChunkSequenceStream(file, ranges);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        Span<byte> filter = stackalloc byte[1];
        long inflated = 0;
        try
        {
            if (!header.Interlaced && header.ColourType != PngColourType.Palette && header.BitDepth >= 8)
            {
                for (int row = 0; row < header.Height; row++)
                {
                    Span<byte> current = samples.AsSpan(row * stride, stride);
                    zlib.ReadExactly(filter);
                    zlib.ReadExactly(current);
                    Unfilter(filter[0], current, row == 0 ? default : samples.AsSpan((row - 1) * stride, stride), filterStep, inflated);
                    inflated += 1 + stride;
                }
            }
            else
            {
                int widestRow = header.RowBytes(header.Width);
                byte[] currentRow = new byte[widestRow], priorRow = new byte[widestRow];
                byte[] passRow = header.Interlaced ? new byte[header.Width * pixelBytes] : [];
                foreach (var (width, height, pass) in Passes(header))
                {
                    int rowBytes = header.RowBytes(width);
                    for (int row = 0; row < height; row++)
                    {
                        Span<byte> current = currentRow.AsSpan(0, rowBytes);
                        zlib.ReadExactly(filter);
                        zlib.ReadExactly(current);
                        Unfilter(filter[0], current, row == 0 ? default : priorRow.AsSpan(0, rowBytes), filterStep, inflated);
                        inflated += 1 + rowBytes;
                        if (pass < 0)
                        {
                            ExpandRow(header, current, width, samples.AsSpan(row * stride, stride), paletteTable, paletteEntries, pixelBytes);
                        }
                        else
                        {
                            var (startX, startY, stepX, stepY) = Adam7[pass];
                            ExpandRow(header, current, width, passRow, paletteTable, paletteEntries, pixelBytes);
                            int target = (startY + row * stepY) * stride + startX * pixelBytes;
                            int targetStep = stepX * pixelBytes;
                            for (int column = 0, source = 0; column < width; column++, target += targetStep)
                            {
                                for (int part = 0; part < pixelBytes; part++) samples[target + part] = passRow[source++];
                            }
                        }
                        (currentRow, priorRow) = (priorRow, currentRow);
                    }
                }
            }
            Span<byte> drain = stackalloc byte[256];
            while (zlib.Read(drain) > 0) { }
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException($"The IDAT data inflates to fewer than the {RawSize(header)} bytes the image needs.");
        }
        return image;
    }

    /// <summary>Each palette entry as its output pixel, RGB or RGBA with alpha from tRNS (255 past its end).</summary>
    private static byte[] PaletteTable(byte[] palette, byte[]? paletteAlpha, int pixelBytes)
    {
        var table = new byte[256 * pixelBytes];
        int entries = palette.Length / 3;
        for (int entry = 0; entry < entries; entry++)
        {
            int target = entry * pixelBytes;
            table[target] = palette[entry * 3];
            table[target + 1] = palette[entry * 3 + 1];
            table[target + 2] = palette[entry * 3 + 2];
            if (pixelBytes == 4) table[target + 3] = paletteAlpha != null && entry < paletteAlpha.Length ? paletteAlpha[entry] : (byte)0xFF;
        }
        return table;
    }

    /// <summary>The loops index through references without bounds checks, so the spans' lengths are checked here.</summary>
    private static void Unfilter(byte filter, Span<byte> current, ReadOnlySpan<byte> prior, int step, long offset)
    {
        int length = current.Length;
        if (!prior.IsEmpty && prior.Length != length) throw new ArgumentException("The row above has another length.", nameof(prior));
        ref byte here = ref MemoryMarshal.GetReference(current);
        switch (filter)
        {
            case 0:
                return;
            case 1:
                for (int index = step; index < length; index++) Unsafe.Add(ref here, index) += Unsafe.Add(ref here, index - step);
                return;
            case 2:
                if (!prior.IsEmpty) AddRowAbove(current, prior);
                return;
            case 3:
            {
                if (prior.IsEmpty)
                {
                    for (int index = step; index < length; index++) Unsafe.Add(ref here, index) += (byte)(Unsafe.Add(ref here, index - step) >> 1);
                    return;
                }
                ref byte above = ref MemoryMarshal.GetReference(prior);
                int vectorDone = UnfilterPixels(ref here, ref above, length, step, paeth: false);
                if (vectorDone > 0)
                {
                    for (int index = vectorDone; index < length; index++)
                        Unsafe.Add(ref here, index) += (byte)((Unsafe.Add(ref here, index - step) + Unsafe.Add(ref above, index)) >> 1);
                    return;
                }
                int firstPixel = Math.Min(step, length);
                for (int index = 0; index < firstPixel; index++) Unsafe.Add(ref here, index) += (byte)(Unsafe.Add(ref above, index) >> 1);
                for (int index = step; index < length; index++)
                    Unsafe.Add(ref here, index) += (byte)((Unsafe.Add(ref here, index - step) + Unsafe.Add(ref above, index)) >> 1);
                return;
            }
            case 4:
            {
                if (prior.IsEmpty)
                {
                    // Paeth with no row above predicts the left byte, as Sub does.
                    for (int index = step; index < length; index++) Unsafe.Add(ref here, index) += Unsafe.Add(ref here, index - step);
                    return;
                }
                ref byte above = ref MemoryMarshal.GetReference(prior);
                int vectorDone = UnfilterPixels(ref here, ref above, length, step, paeth: true);
                if (vectorDone > 0)
                {
                    for (int index = vectorDone; index < length; index++)
                        Unsafe.Add(ref here, index) += Paeth(Unsafe.Add(ref here, index - step), Unsafe.Add(ref above, index), Unsafe.Add(ref above, index - step));
                    return;
                }
                int firstPixel = Math.Min(step, length);
                for (int index = 0; index < firstPixel; index++) Unsafe.Add(ref here, index) += Unsafe.Add(ref above, index);
                for (int index = step; index < length; index++)
                    Unsafe.Add(ref here, index) += Paeth(Unsafe.Add(ref here, index - step), Unsafe.Add(ref above, index), Unsafe.Add(ref above, index - step));
                return;
            }
            default:
                throw new InvalidDataException($"The row at byte {offset} of the inflated data has filter type {filter}; PNG defines 0 to 4.");
        }
    }

    /// <summary>Each pixel needs the one before, so a vector gains one pixel with the left pixel kept in a register.</summary>
    private static int UnfilterPixels(ref byte here, ref byte above, int length, int step, bool paeth)
    {
        if (!Vector128.IsHardwareAccelerated || (step != 3 && step != 4 && step != 6 && step != 8)) return 0;
        int loadWidth = step <= 4 ? 4 : 8;
        Vector128<short> byteMask = Vector128.Create((short)0xFF);
        Vector128<short> left = Vector128<short>.Zero, upperLeft = Vector128<short>.Zero;
        int index = 0;
        for (; index + loadWidth <= length; index += step)
        {
            Vector128<short> up = LoadPixel(ref Unsafe.Add(ref above, index), loadWidth);
            Vector128<short> raw = LoadPixel(ref Unsafe.Add(ref here, index), loadWidth);
            Vector128<short> prediction;
            if (paeth)
            {
                Vector128<short> distanceLeft = Vector128.Abs(up - upperLeft);
                Vector128<short> distanceAbove = Vector128.Abs(left - upperLeft);
                Vector128<short> distanceUpperLeft = Vector128.Abs(left + up - upperLeft - upperLeft);
                prediction = Vector128.ConditionalSelect(Vector128.LessThan(distanceAbove, distanceLeft), up, left);
                Vector128<short> best = Vector128.Min(distanceLeft, distanceAbove);
                prediction = Vector128.ConditionalSelect(Vector128.LessThan(distanceUpperLeft, best), upperLeft, prediction);
            }
            else
            {
                prediction = Vector128.ShiftRightLogical(left + up, 1);
            }
            Vector128<short> value = (raw + prediction) & byteMask;
            ulong packed = Vector128.Narrow(value.AsUInt16(), value.AsUInt16()).AsUInt64().ToScalar();
            StorePixel(ref Unsafe.Add(ref here, index), packed, step);
            left = value;
            upperLeft = up;
        }
        return index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> LoadPixel(ref byte source, int width) => width == 4
        ? Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref source)).AsByte()).AsInt16()
        : Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref source)).AsByte()).AsInt16();

    /// <summary>Writes only the pixel's own bytes: a wider store would overwrite the next pixel's filtered bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePixel(ref byte target, ulong packed, int step)
    {
        switch (step)
        {
            case 3:
                Unsafe.WriteUnaligned(ref target, (ushort)packed);
                Unsafe.Add(ref target, 2) = (byte)(packed >> 16);
                break;
            case 4:
                Unsafe.WriteUnaligned(ref target, (uint)packed);
                break;
            case 6:
                Unsafe.WriteUnaligned(ref target, (uint)packed);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, 4), (ushort)(packed >> 32));
                break;
            default:
                Unsafe.WriteUnaligned(ref target, packed);
                break;
        }
    }

    private static void AddRowAbove(Span<byte> current, ReadOnlySpan<byte> prior)
    {
        int index = 0;
        if (Vector.IsHardwareAccelerated)
        {
            for (; index + Vector<byte>.Count <= current.Length; index += Vector<byte>.Count)
                (new Vector<byte>(current[index..]) + new Vector<byte>(prior[index..])).CopyTo(current[index..]);
        }
        for (; index < current.Length; index++) current[index] += prior[index];
    }

    /// <summary>The spec's tie order as strict comparisons, which the JIT turns into conditional moves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Paeth(int left, int above, int upperLeft)
    {
        int distanceLeft = Math.Abs(above - upperLeft);
        int distanceAbove = Math.Abs(left - upperLeft);
        int distanceUpperLeft = Math.Abs(left + above - 2 * upperLeft);
        int prediction = left, best = distanceLeft;
        prediction = distanceAbove < best ? above : prediction;
        best = Math.Min(distanceAbove, best);
        prediction = distanceUpperLeft < best ? upperLeft : prediction;
        return (byte)prediction;
    }

    private static void ExpandRow(Header header, ReadOnlySpan<byte> source, int width, Span<byte> target, byte[] paletteTable, int paletteEntries, int pixelBytes)
    {
        int depth = header.BitDepth;
        if (header.ColourType != PngColourType.Palette && depth >= 8)
        {
            source[..(width * pixelBytes)].CopyTo(target);
            return;
        }
        int mask = (1 << depth) - 1;
        int pixelsPerByte = 8 / depth;
        if (header.ColourType == PngColourType.Palette)
        {
            for (int column = 0; column < width; column++)
            {
                int index = depth == 8 ? source[column] : (source[column / pixelsPerByte] >> (8 - depth * (column % pixelsPerByte + 1))) & mask;
                if (index >= paletteEntries)
                    throw new InvalidDataException($"A pixel uses palette index {index}; the palette has {paletteEntries} entries.");
                paletteTable.AsSpan(index * pixelBytes, pixelBytes).CopyTo(target.Slice(column * pixelBytes, pixelBytes));
            }
            return;
        }
        int scale = 255 / mask;
        for (int column = 0; column < width; column++)
        {
            int value = (source[column / pixelsPerByte] >> (8 - depth * (column % pixelsPerByte + 1))) & mask;
            target[column] = (byte)(value * scale);
        }
    }

    /// <summary>The data of consecutive IDAT chunks read as one stream, without copying them together.</summary>
    private sealed class ChunkSequenceStream(byte[] file, List<(int Offset, int Length)> ranges) : Stream
    {
        private int _range;
        private int _within;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            while (_range < ranges.Count && _within == ranges[_range].Length)
            {
                _range++;
                _within = 0;
            }
            if (_range == ranges.Count || buffer.IsEmpty) return 0;
            var (start, length) = ranges[_range];
            int count = Math.Min(buffer.Length, length - _within);
            file.AsSpan(start + _within, count).CopyTo(buffer);
            _within += count;
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
