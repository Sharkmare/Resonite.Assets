using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Resonite.Assets.Binary;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

public class PngTests
{
    private static readonly (int Width, int Height)[] Sizes = [(1, 1), (2, 3), (7, 5), (9, 9), (33, 17)];

    private static PixelImage Noise(int width, int height, PixelLayout layout, int bitDepth, int seed)
    {
        var image = new PixelImage(width, height, layout, bitDepth);
        new Random(seed).NextBytes(image.Samples);
        return image;
    }

    /// <summary>Built chunk by chunk, so a test says exactly what the file holds, even what a writer refuses.</summary>
    private static byte[] BuildPng(int width, int height, int bitDepth, PngColourType colourType, byte[] filteredRows, bool interlaced = false, params (string Type, byte[] Data)[] beforeData)
    {
        using var file = new MemoryStream();
        file.Write(PngFormat.Signature);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = (byte)bitDepth;
        header[9] = (byte)colourType;
        header[12] = interlaced ? (byte)1 : (byte)0;
        Chunk(file, "IHDR", header);
        foreach (var (type, data) in beforeData) Chunk(file, type, data);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(filteredRows);
        Chunk(file, "IDAT", compressed.ToArray());
        Chunk(file, "IEND", []);
        return file.ToArray();
    }

    private static void Chunk(Stream file, string type, byte[] data)
    {
        var field = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(field, (uint)data.Length);
        file.Write(field);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        file.Write(typeBytes);
        file.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(field, Crc32.Append(Crc32.Compute(typeBytes), data));
        file.Write(field);
    }

    private static int ChunkOffset(byte[] file, string type)
    {
        int position = PngFormat.Signature.Length;
        while (position < file.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(position));
            if (Encoding.ASCII.GetString(file, position + 4, 4) == type) return position;
            position += 12 + length;
        }
        throw new InvalidOperationException($"No {type} chunk.");
    }

    [Fact]
    public void Crc32_gives_the_standard_check_value()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8));
        Assert.Equal(Crc32.Compute("123456789"u8), Crc32.Append(Crc32.Compute("1234"u8), "56789"u8));
    }

    public static TheoryData<PixelLayout, int, PngFilterChoice, bool> WriteCases()
    {
        var cases = new TheoryData<PixelLayout, int, PngFilterChoice, bool>();
        foreach (PixelLayout layout in Enum.GetValues<PixelLayout>())
        {
            foreach (int depth in new[] { 8, 16 })
            {
                foreach (PngFilterChoice filter in Enum.GetValues<PngFilterChoice>()) cases.Add(layout, depth, filter, false);
                cases.Add(layout, depth, PngFilterChoice.Adaptive, true);
            }
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(WriteCases))]
    public void Read_of_write_gives_back_every_sample(PixelLayout layout, int bitDepth, PngFilterChoice filter, bool interlaced)
    {
        foreach (var (width, height) in Sizes)
        {
            PixelImage image = Noise(width, height, layout, bitDepth, width * 31 + height);
            byte[] file = PngFormat.Write(image, new PngWriteOptions { Filter = filter, Interlaced = interlaced });
            PngImage read = PngFormat.Read(file);
            Assert.True(image.SameSamples(read.Pixels), $"{width}x{height} {layout} {bitDepth}-bit {filter}{(interlaced ? " adam7" : "")}");
            Assert.Equal(interlaced, read.Info.Interlaced);
            Assert.Equal(bitDepth, read.Info.BitDepth);
        }
    }

    [Fact]
    public void Adaptive_filtering_uses_more_than_one_filter_on_a_mixed_image()
    {
        var image = new PixelImage(64, 64, PixelLayout.Rgb, 8);
        var random = new Random(7);
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64 * 3; x++) image.Samples[y * 192 + x] = y < 32 ? (byte)(x + y) : (byte)random.Next(256);
        }
        byte[] file = PngFormat.Write(image);
        int idat = ChunkOffset(file, "IDAT");
        int length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(idat));
        using var zlib = new ZLibStream(new MemoryStream(file, idat + 8, length), CompressionMode.Decompress);
        var raw = new byte[64 * 193];
        zlib.ReadExactly(raw);
        var filters = Enumerable.Range(0, 64).Select(row => raw[row * 193]).Distinct().ToList();
        Assert.True(filters.Count > 1, $"Every row used filter {filters[0]}.");
        Assert.True(image.SameSamples(PngFormat.Read(file).Pixels));
    }

    [Fact]
    public void Metadata_is_read_and_written_back_without_being_applied()
    {
        var image = Noise(5, 4, PixelLayout.Rgb, 16, 3);
        byte[] profile = Encoding.ASCII.GetBytes("not a real profile, only bytes to carry");
        var metadata = new PngInfo
        {
            ColourType = PngColourType.Rgb, BitDepth = 16, Gamma = 45455, SrgbIntent = 1, IccProfileName = "Test profile",
            IccProfile = profile, TransparentColour = [1, 2, 3],
        };
        PngImage read = PngFormat.Read(PngFormat.Write(image, new PngWriteOptions { Metadata = metadata }));
        Assert.True(image.SameSamples(read.Pixels));
        Assert.Equal(45455u, read.Info.Gamma);
        Assert.Equal((byte)1, read.Info.SrgbIntent);
        Assert.Equal("Test profile", read.Info.IccProfileName);
        Assert.Equal(profile, read.Info.IccProfile);
        Assert.Equal(new ushort[] { 1, 2, 3 }, read.Info.TransparentColour);
    }

    [Theory]
    [InlineData(1, new byte[] { 0b1010_0000 }, new byte[] { 255, 0, 255 })]
    [InlineData(2, new byte[] { 0b0001_1011 }, new byte[] { 0, 85, 170 })]
    [InlineData(4, new byte[] { 0x0F, 0x80 }, new byte[] { 0, 255, 136 })]
    public void Gray_below_8_bits_is_scaled_by_repeating_its_bits(int bitDepth, byte[] row, byte[] expected)
    {
        byte[] file = BuildPng(3, 1, bitDepth, PngColourType.Gray, [0, .. row]);
        PngImage read = PngFormat.Read(file);
        Assert.Equal(PixelLayout.Gray, read.Pixels.Layout);
        Assert.Equal(8, read.Pixels.BitDepth);
        Assert.Equal(expected, read.Pixels.Samples);
    }

    [Fact]
    public void A_palette_image_with_trns_becomes_rgba_and_entries_past_trns_are_opaque()
    {
        byte[] palette = [10, 20, 30, 40, 50, 60, 70, 80, 90];
        byte[] file = BuildPng(3, 1, 2, PngColourType.Palette, [0, 0b0001_1000], false, ("PLTE", palette), ("tRNS", [128]));
        PngImage read = PngFormat.Read(file);
        Assert.Equal(PixelLayout.Rgba, read.Pixels.Layout);
        Assert.Equal(new byte[] { 10, 20, 30, 128, 40, 50, 60, 255, 70, 80, 90, 255 }, read.Pixels.Samples);
    }

    [Fact]
    public void A_palette_index_past_the_palette_is_refused()
    {
        byte[] file = BuildPng(1, 1, 8, PngColourType.Palette, [0, 2], false, ("PLTE", [1, 2, 3, 4, 5, 6]));
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.Read(file));
        Assert.Contains("palette index 2", error.Message);
    }

    [Fact]
    public void A_trns_colour_becomes_alpha_only_when_asked()
    {
        byte[] file = BuildPng(3, 1, 4, PngColourType.Gray, [0, 0x5F, 0x50], false, ("tRNS", [0, 5]));
        PngImage read = PngFormat.Read(file);
        Assert.Equal(PixelLayout.Gray, read.Pixels.Layout);
        Assert.Equal(new byte[] { 85, 255, 85 }, read.Pixels.Samples);
        Assert.Equal(new byte[] { 85, 0, 255, 255, 85, 0 }, read.WithTransparentColourAsAlpha().Samples);
    }

    [Fact]
    public void Adam7_with_empty_passes_reads_the_same_as_plain()
    {
        foreach (var (width, height) in new[] { (1, 1), (1, 9), (9, 1), (3, 2), (8, 8) })
        {
            PixelImage image = Noise(width, height, PixelLayout.Rgba, 8, width + height);
            PixelImage plain = PngFormat.Read(PngFormat.Write(image)).Pixels;
            PixelImage interlaced = PngFormat.Read(PngFormat.Write(image, new PngWriteOptions { Interlaced = true })).Pixels;
            Assert.True(plain.SameSamples(interlaced), $"{width}x{height}");
        }
    }

    [Fact]
    public void A_damaged_chunk_fails_its_crc()
    {
        byte[] file = PngFormat.Write(Noise(8, 8, PixelLayout.Rgb, 8, 1));
        file[ChunkOffset(file, "IDAT") + 10] ^= 0x01;
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.Read(file));
        Assert.Contains("IDAT", error.Message);
        Assert.Contains("CRC", error.Message);
    }

    [Fact]
    public void A_damaged_ancillary_chunk_is_dropped_by_name_and_the_image_kept()
    {
        var image = Noise(3, 3, PixelLayout.Rgb, 8, 2);
        byte[] file = PngFormat.Write(image, new PngWriteOptions { Metadata = new PngInfo { ColourType = PngColourType.Rgb, BitDepth = 8, Gamma = 45455 } });
        file[ChunkOffset(file, "gAMA") + 8] ^= 0x01;
        PngImage read = PngFormat.Read(file);
        Assert.True(image.SameSamples(read.Pixels));
        Assert.Null(read.Info.Gamma);
        Assert.Equal(["gAMA"], read.Info.DamagedChunks);
    }

    [Fact]
    public void Damaged_image_data_with_a_valid_crc_fails_the_zlib_check()
    {
        var rows = new byte[4 * (1 + 4)];
        byte[] file = BuildPng(4, 4, 8, PngColourType.Gray, rows);
        int idat = ChunkOffset(file, "IDAT");
        int length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(idat));
        file[idat + 8 + length - 1] ^= 0xFF;
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(idat + 8 + length), Crc32.Compute(file.AsSpan(idat + 4, 4 + length)));
        Assert.Throws<InvalidDataException>(() => PngFormat.Read(file));
    }

    [Fact]
    public void Image_data_is_read_through_to_the_zlib_checksum_past_extra_bytes()
    {
        // A reader that stops once it has the image never sees the damaged Adler-32.
        var rows = new byte[2 * (1 + 2) + 4096];
        byte[] file = BuildPng(2, 2, 8, PngColourType.Gray, rows);
        Assert.Equal(new byte[4], PngFormat.Read(file).Pixels.Samples);
        int idat = ChunkOffset(file, "IDAT");
        int length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(idat));
        file[idat + 8 + length - 1] ^= 0xFF;
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(idat + 8 + length), Crc32.Compute(file.AsSpan(idat + 4, 4 + length)));
        Assert.Throws<InvalidDataException>(() => PngFormat.Read(file));
    }

    [Fact]
    public void Paeth_breaks_a_tie_between_above_and_upper_left_towards_above()
    {
        // At (1, 1) above and upper left tie and the spec takes above, filtered by hand so no writer masks it.
        byte[] file = BuildPng(2, 2, 8, PngColourType.Gray, [0, 10, 8, 4, 1, 0]);
        Assert.Equal(new byte[] { 10, 8, 11, 8 }, PngFormat.Read(file).Pixels.Samples);
    }

    /// <summary>Three pixels wide so a 3-byte pixel's tie is still inside the whole-pixel path.</summary>
    [Theory]
    [InlineData(PngColourType.Rgb, 3)]
    [InlineData(PngColourType.Rgba, 4)]
    public void Paeth_breaks_the_same_tie_on_whole_pixels(PngColourType colourType, int channels)
    {
        byte[] Pixels(params byte[] values) => values.SelectMany(value => Enumerable.Repeat(value, channels)).ToArray();
        byte[] rows = [0, .. Pixels(10, 8, 8), 4, .. Pixels(1, 0, 0)];
        byte[] file = BuildPng(3, 2, 8, colourType, rows);
        Assert.Equal(Pixels(10, 8, 8, 11, 8, 8), PngFormat.Read(file).Pixels.Samples);
    }

    [Fact]
    public void Too_little_image_data_is_refused()
    {
        byte[] file = BuildPng(4, 4, 8, PngColourType.Gray, new byte[3 * 5]);
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.Read(file));
        Assert.Contains("fewer than", error.Message);
    }

    [Fact]
    public void A_filter_type_past_4_is_refused()
    {
        byte[] file = BuildPng(1, 1, 8, PngColourType.Gray, [5, 0]);
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.Read(file));
        Assert.Contains("filter type 5", error.Message);
    }

    [Fact]
    public void An_unknown_critical_chunk_is_refused_by_name_and_an_unknown_ancillary_one_is_skipped()
    {
        byte[] critical = BuildPng(1, 1, 8, PngColourType.Gray, [0, 7], false, ("ZZZZ", [1]));
        var error = Assert.Throws<NotSupportedException>(() => PngFormat.Read(critical));
        Assert.Contains("ZZZZ", error.Message);

        PngImage read = PngFormat.Read(BuildPng(1, 1, 8, PngColourType.Gray, [0, 7], false, ("zzZz", [1])));
        Assert.Equal(["zzZz"], read.Info.SkippedChunks);
        Assert.Equal(new byte[] { 7 }, read.Pixels.Samples);
    }

    [Theory]
    [InlineData(PngColourType.Rgb, 4)]
    [InlineData(PngColourType.Palette, 16)]
    [InlineData(PngColourType.Gray, 3)]
    public void A_depth_the_colour_type_does_not_allow_is_refused(PngColourType colourType, int bitDepth)
    {
        byte[] file = BuildPng(1, 1, bitDepth, colourType, [0, 0, 0, 0, 0, 0, 0]);
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.Read(file));
        Assert.Contains($"bit depth {bitDepth}", error.Message);
    }

    [Fact]
    public void A_wrong_signature_is_refused()
    {
        byte[] file = PngFormat.Write(Noise(2, 2, PixelLayout.Gray, 8, 1));
        file[4] = (byte)'\n';
        Assert.Throws<InvalidDataException>(() => PngFormat.Read(file));
    }

    [Fact]
    public void Sixteen_bit_samples_keep_their_low_byte_in_rgba_floats()
    {
        var image = new PixelImage(1, 1, PixelLayout.Gray, 16, [0x12, 0x34]);
        RgbaImage floats = PngFormat.Read(PngFormat.Write(image)).Pixels.ToRgbaImage();
        Assert.Equal(0x1234 / 65535f, floats[0, 0, 0]);
        Assert.Equal(1f, floats[0, 0, 3]);
    }

    [Theory]
    [InlineData(64 << 20, false)]
    [InlineData((64 << 20) + 1, true)]
    public void An_icc_profile_is_inflated_only_to_its_limit(int length, bool refused)
    {
        var info = new PngInfo { ColourType = PngColourType.Gray, BitDepth = 8, IccProfile = new byte[length] };
        byte[] file = PngFormat.Write(new PixelImage(1, 1, PixelLayout.Gray, 8), new PngWriteOptions { Metadata = info });

        if (refused) Assert.Contains("iCCP profile inflates past", Assert.Throws<InvalidDataException>(() => PngFormat.Read(file)).Message);
        else Assert.Equal(length, PngFormat.Read(file).Info.IccProfile!.Length);
    }
}
