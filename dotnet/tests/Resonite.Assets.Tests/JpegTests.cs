using System.Text.Json.Nodes;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

public class JpegTests
{
    /// <summary>T.83's 1 step of IDCT error grows to 3 through the colour equations (1 + 1.772 for blue).</summary>
    private const int GrayTolerance = 1;
    private const int ColourTolerance = 3;

    private static string Folder => Path.Combine(FixtureFiles.Root, "jpeg");

    private static JsonArray Manifest() => JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "cases.json")))!["cases"]!.AsArray();

    private static JsonNode Case(string fileName) => Manifest().Single(entry => entry!["file"]!.GetValue<string>() == fileName)!;

    private static byte[] Fixture(string fileName) => File.ReadAllBytes(Path.Combine(Folder, fileName));

    public static TheoryData<string> CaseNames() => [.. Manifest().Select(entry => entry!["file"]!.GetValue<string>())];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Each_fixture_decodes_within_the_idct_tolerance_of_libjpeg_turbo(string fileName)
    {
        JsonNode entry = Case(fileName);
        JpegImage jpeg = JpegFormat.Read(Fixture(fileName));
        byte[] expected = Fixture(entry["expected"]!.GetValue<string>());
        int components = entry["components"]!.GetValue<int>();
        Assert.Equal(entry["width"]!.GetValue<int>(), jpeg.Pixels.Width);
        Assert.Equal(entry["height"]!.GetValue<int>(), jpeg.Pixels.Height);
        Assert.Equal(components == 1 ? PixelLayout.Gray : PixelLayout.Rgb, jpeg.Pixels.Layout);
        Assert.Equal(expected.Length, jpeg.Pixels.Samples.Length);

        int tolerance = components == 1 ? GrayTolerance : ColourTolerance;
        int largest = 0, differing = 0;
        for (int index = 0; index < expected.Length; index++)
        {
            int gap = Math.Abs(expected[index] - jpeg.Pixels.Samples[index]);
            largest = Math.Max(largest, gap);
            if (gap != 0) differing++;
        }
        Assert.True(largest <= tolerance, $"{fileName}: largest difference {largest}, {differing} of {expected.Length} samples differ");
        // The tolerance covers rounding, not a shifted image: most samples agree exactly.
        Assert.True(differing * 4 < expected.Length, $"{fileName}: {differing} of {expected.Length} samples differ");

        Assert.Equal(entry["progressive"]!.GetValue<bool>(), jpeg.Info.Progressive);
        Assert.Equal(entry["restarts"]!.GetValue<bool>(), jpeg.Info.RestartInterval > 0);
        Assert.Equal(entry["orientation"]?.GetValue<int>(), jpeg.Info.Orientation);
        JpegColourTransform transform = components == 1 ? JpegColourTransform.None : entry["rgb"]!.GetValue<bool>() ? JpegColourTransform.Rgb : JpegColourTransform.YCbCr;
        Assert.Equal(transform, jpeg.Info.ColourTransform);
    }

    [Fact]
    public void Sampling_is_reported_per_component()
    {
        Assert.Equal("2x2,1x1,1x1", JpegFormat.Read(Fixture("colour_420.jpg")).Info.Sampling);
        Assert.Equal("2x1,1x1,1x1", JpegFormat.Read(Fixture("colour_422.jpg")).Info.Sampling);
        Assert.Equal("1x1,1x1,1x1", JpegFormat.Read(Fixture("colour_444.jpg")).Info.Sampling);
    }

    private static byte[] WithFrameMarker(string fileName, byte sofCode)
    {
        byte[] file = Fixture(fileName);
        int frame = IndexOfMarker(file, 0xC0);
        file[frame + 1] = sofCode;
        return file;
    }

    private static int IndexOfMarker(byte[] file, byte code)
    {
        for (int index = 2; index + 1 < file.Length; index++)
        {
            if (file[index] == 0xFF && file[index + 1] == code) return index;
        }
        throw new InvalidOperationException($"No marker {code:X2}.");
    }

    [Theory]
    [InlineData((byte)0xC9, "arithmetic coding")]
    [InlineData((byte)0xCA, "arithmetic coding")]
    [InlineData((byte)0xC3, "lossless JPEG")]
    [InlineData((byte)0xC5, "hierarchical JPEG")]
    public void A_coding_this_reader_does_not_decode_is_refused_by_name(byte sofCode, string name)
    {
        var error = Assert.Throws<NotSupportedException>(() => JpegFormat.Read(WithFrameMarker("colour_420.jpg", sofCode)));
        Assert.Contains(name, error.Message);
    }

    [Fact]
    public void Twelve_bit_samples_are_refused_by_name()
    {
        byte[] file = Fixture("gray_baseline.jpg");
        file[IndexOfMarker(file, 0xC0) + 4] = 12;
        var error = Assert.Throws<NotSupportedException>(() => JpegFormat.Read(file));
        Assert.Contains("12-bit", error.Message);
    }

    [Fact]
    public void The_list_of_what_is_refused_names_each_refusal()
    {
        foreach (string name in new[] { "arithmetic coding", "12-bit", "lossless JPEG", "hierarchical JPEG", "CMYK" })
            Assert.Contains(JpegFormat.Unsupported, entry => entry.Contains(name));
    }

    [Fact]
    public void A_file_cut_inside_its_scan_is_refused()
    {
        byte[] file = Fixture("colour_420.jpg");
        int scan = IndexOfMarker(file, 0xDA);
        byte[] cut = file[..(scan + (file.Length - scan) / 2)];
        Assert.Throws<InvalidDataException>(() => JpegFormat.Read(cut));
    }

    [Fact]
    public void A_restart_marker_out_of_sequence_is_refused()
    {
        byte[] file = Fixture("colour_420_restarts.jpg");
        int restart = IndexOfMarker(file, 0xD0);
        file[restart + 1] = 0xD3;
        var error = Assert.Throws<InvalidDataException>(() => JpegFormat.Read(file));
        Assert.Contains("restart marker D0", error.Message);
    }

    [Fact]
    public void A_missing_huffman_table_is_refused()
    {
        byte[] file = Fixture("gray_baseline.jpg");
        int table = IndexOfMarker(file, 0xC4);
        file[table + 1] = 0xFE;
        Assert.Throws<InvalidDataException>(() => JpegFormat.Read(file));
    }

    /// <summary>Values within 0.01 of a half are skipped: the 16-bit fixed point may round them either way.</summary>
    [Fact]
    public void YCbCr_converts_by_the_jfif_equations()
    {
        Span<byte> rgb = stackalloc byte[3];
        int checkedSamples = 0;
        for (int luma = 0; luma < 256; luma++)
        {
            for (int blue = 0; blue < 256; blue++)
            {
                for (int red = 0; red < 256; red++)
                {
                    JpegFormat.YCbCrToRgb(luma, blue, red, rgb);
                    double[] exact =
                    [
                        luma + 1.402 * (red - 128),
                        luma - 0.344136 * (blue - 128) - 0.714136 * (red - 128),
                        luma + 1.772 * (blue - 128),
                    ];
                    for (int channel = 0; channel < 3; channel++)
                    {
                        double fraction = exact[channel] - Math.Floor(exact[channel]);
                        if (Math.Abs(fraction - 0.5) < 0.01) continue;
                        int expected = (int)Math.Clamp(Math.Floor(exact[channel] + 0.5), 0, 255);
                        Assert.True(expected == rgb[channel], $"Y {luma} Cb {blue} Cr {red} channel {channel}: {rgb[channel]}, JFIF gives {expected}");
                        checkedSamples++;
                    }
                }
            }
        }
        Assert.True(checkedSamples > 49_000_000, $"only {checkedSamples} samples were away from a tie");
    }

    /// <summary>A stride wider than the block, and coefficients that clamp at both ends.</summary>
    [Fact]
    public void The_vector_inverse_dct_gives_the_scalar_bytes()
    {
        Assert.True(JpegFormat.VectorTransformAvailable, "this processor has no AVX2, so the decoder runs only the scalar transform");
        const int Stride = 24;
        var random = new Random(8);
        var coefficients = new short[64];
        var quant = new ushort[64];
        var vector = new byte[8 * Stride];
        var scalar = new byte[8 * Stride];
        for (int block = 0; block < 20000; block++)
        {
            int nonZero = 1 + block % 64;
            int magnitude = block % 3 == 0 ? 2047 : 64;
            for (int index = 0; index < 64; index++)
            {
                coefficients[index] = index < nonZero || random.Next(4) == 0 ? (short)random.Next(-magnitude, magnitude + 1) : (short)0;
                quant[index] = (ushort)random.Next(1, block % 2 == 0 ? 8 : 100);
            }
            JpegFormat.TransformBlock(coefficients, quant, vector, Stride, vectorised: true);
            JpegFormat.TransformBlock(coefficients, quant, scalar, Stride, vectorised: false);
            Assert.True(vector.AsSpan().SequenceEqual(scalar), $"block {block} differs");
        }
    }

    /// <summary>IEEE 1180-1990, the accuracy test T.83 points to.</summary>
    [Theory]
    [InlineData(-128, 127, 1)]
    [InlineData(-5, 5, 2)]
    [InlineData(-128, 127, -3)]
    public void The_inverse_dct_meets_ieee_1180_accuracy(int low, int high, int sign)
    {
        const int Blocks = 10000;
        var random = new Random(1180 + low * sign);
        double[,] basis = new double[8, 8];
        for (int frequency = 0; frequency < 8; frequency++)
        {
            for (int position = 0; position < 8; position++)
                basis[frequency, position] = (frequency == 0 ? Math.Sqrt(0.125) : 0.5) * Math.Cos((2 * position + 1) * frequency * Math.PI / 16);
        }
        var squaredError = new double[64];
        var signedError = new double[64];
        int peak = 0;
        var coefficients = new short[64];
        ushort[] unitQuant = Enumerable.Repeat((ushort)1, 64).ToArray();
        var ours = new byte[64];
        for (int block = 0; block < Blocks; block++)
        {
            var samples = new double[64];
            for (int index = 0; index < 64; index++) samples[index] = sign * random.Next(low, high + 1);
            for (int v = 0; v < 8; v++)
            {
                for (int u = 0; u < 8; u++)
                {
                    double sum = 0;
                    for (int y = 0; y < 8; y++)
                    {
                        for (int x = 0; x < 8; x++) sum += samples[y * 8 + x] * basis[v, y] * basis[u, x];
                    }
                    coefficients[v * 8 + u] = (short)Math.Clamp(Math.Round(sum), -2048, 2047);
                }
            }
            JpegFormat.TransformBlock(coefficients, unitQuant, ours, 8, JpegFormat.VectorTransformAvailable);
            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    double sum = 0;
                    for (int v = 0; v < 8; v++)
                    {
                        for (int u = 0; u < 8; u++) sum += coefficients[v * 8 + u] * basis[v, y] * basis[u, x];
                    }
                    int reference = (int)Math.Clamp(Math.Round(sum + 128), 0, 255);
                    int error = ours[y * 8 + x] - reference;
                    peak = Math.Max(peak, Math.Abs(error));
                    squaredError[y * 8 + x] += error * error;
                    signedError[y * 8 + x] += error;
                }
            }
        }
        Assert.True(peak <= 1, $"peak error {peak}");
        Assert.True(squaredError.Max() / Blocks <= 0.06, $"worst position mean square error {squaredError.Max() / Blocks}");
        Assert.True(squaredError.Sum() / Blocks / 64 <= 0.02, $"overall mean square error {squaredError.Sum() / Blocks / 64}");
        Assert.True(signedError.Max(Math.Abs) / Blocks <= 0.015, $"worst position mean error {signedError.Max(Math.Abs) / Blocks}");
        Assert.True(Math.Abs(signedError.Sum()) / Blocks / 64 <= 0.0015, $"overall mean error {signedError.Sum() / Blocks / 64}");
    }
}
