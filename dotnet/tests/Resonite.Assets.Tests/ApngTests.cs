using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Resonite.Assets.Binary;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

public class ApngTests
{
    private static string FixtureFolder => Path.Combine(FixtureFiles.Root, "apng");

    public sealed record FixtureCase(
        string File, string Expected, int Width, int Height, int BitDepth, int Frames, int[][] Delays, int Plays,
        bool DefaultImageIsFrame, string Source, int Tolerance);

    public static TheoryData<string> CaseNames()
    {
        var names = new TheoryData<string>();
        foreach (FixtureCase fixture in LoadCases()) names.Add(fixture.File);
        return names;
    }

    private static List<FixtureCase> LoadCases()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureFolder, "cases.json")));
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        return document.RootElement.GetProperty("cases").Deserialize<List<FixtureCase>>(options)!;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Every_fixture_frame_matches_its_expected_composite(string name)
    {
        FixtureCase fixture = LoadCases().Single(candidate => candidate.File == name);
        ApngImage apng = PngFormat.ReadAnimated(Path.Combine(FixtureFolder, fixture.File));
        AnimatedImage animation = apng.Animation;
        Assert.Equal(fixture.Frames, animation.Frames.Count);
        Assert.Equal(fixture.Plays, animation.LoopCount);
        Assert.Equal(fixture.DefaultImageIsFrame, animation.StillFallback == null);
        Assert.Equal(fixture.Delays.Select(delay => new FrameDelay(delay[0], delay[1])), animation.Frames.Select(frame => frame.Delay));
        byte[] expected = File.ReadAllBytes(Path.Combine(FixtureFolder, fixture.Expected));
        int bytesPerSample = fixture.BitDepth / 8;
        int frameBytes = fixture.Width * fixture.Height * 4 * bytesPerSample;
        Assert.Equal(expected.Length, frameBytes * fixture.Frames);
        for (int index = 0; index < fixture.Frames; index++)
        {
            PixelImage canvas = animation.Frames[index].Canvas;
            Assert.Equal((fixture.Width, fixture.Height, PixelLayout.Rgba, fixture.BitDepth), (canvas.Width, canvas.Height, canvas.Layout, canvas.BitDepth));
            int largest = 0;
            for (int sample = 0; sample < frameBytes / bytesPerSample; sample++)
            {
                int want = ExpectedSample(expected, index * frameBytes, sample, bytesPerSample);
                int got = ExpectedSample(canvas.Samples, 0, sample, bytesPerSample);
                largest = Math.Max(largest, Math.Abs(want - got));
            }
            Assert.True(largest <= fixture.Tolerance, $"frame {index} differs by up to {largest}; {fixture.Source} allows {fixture.Tolerance}");
        }
    }

    [Fact]
    public void The_still_reader_returns_the_default_image_and_names_the_animation_chunks()
    {
        byte[] file = File.ReadAllBytes(Path.Combine(FixtureFolder, "rgba8_every_operation_fallback.png"));
        Assert.True(PngFormat.IsAnimated(file));
        PngImage still = PngFormat.Read(file);
        ApngImage animated = PngFormat.ReadAnimated(file);
        Assert.True(still.Pixels.SameSamples(animated.Animation.StillFallback!));
        Assert.Contains("acTL", still.Info.SkippedChunks);
        Assert.Contains("fdAT", still.Info.SkippedChunks);
    }

    [Fact]
    public void A_still_png_is_not_animated_and_the_animated_reader_says_so()
    {
        byte[] file = PngFormat.Write(new PixelImage(2, 2, PixelLayout.Rgba, 8));
        Assert.False(PngFormat.IsAnimated(file));
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.ReadAnimated(file));
        Assert.Contains("still PNG", error.Message);
    }

    [Fact]
    public void A_sequence_number_out_of_order_is_refused()
    {
        byte[] file = Fixture("rgba16_every_operation.png");
        RewriteChunk(file, "fdAT", 0, data => BinaryPrimitives.WriteUInt32BigEndian(data, 99));
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.ReadAnimated(file));
        Assert.Contains("sequence number 99", error.Message);
    }

    [Fact]
    public void A_frame_outside_the_canvas_is_refused()
    {
        byte[] file = Fixture("rgba16_every_operation.png");
        RewriteChunk(file, "fcTL", 1, data => BinaryPrimitives.WriteUInt32BigEndian(data[12..], 6));
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.ReadAnimated(file));
        Assert.Contains("outside the 12x10 image", error.Message);
    }

    [Fact]
    public void A_frame_count_other_than_acTL_declares_is_refused()
    {
        byte[] file = Fixture("rgba16_every_operation.png");
        RewriteChunk(file, "acTL", 0, data => BinaryPrimitives.WriteUInt32BigEndian(data, 6));
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.ReadAnimated(file));
        Assert.Contains("declares 6 frames; the file has 5", error.Message);
    }

    [Fact]
    public void A_default_image_frame_smaller_than_the_canvas_is_refused()
    {
        byte[] file = Fixture("rgba16_every_operation.png");
        RewriteChunk(file, "fcTL", 0, data => BinaryPrimitives.WriteUInt32BigEndian(data[4..], 11));
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.ReadAnimated(file));
        Assert.Contains("whole 12x10 image", error.Message);
    }

    [Fact]
    public void A_damaged_animation_chunk_refuses_the_animation_but_not_the_still_image()
    {
        byte[] file = Fixture("rgba16_every_operation.png");
        (int start, int length) = FindChunk(file, "fcTL", 2);
        file[start + 8 + length] ^= 0xFF;
        Assert.Contains("fcTL", PngFormat.Read(file).Info.DamagedChunks);
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.ReadAnimated(file));
        Assert.Contains("fails its CRC", error.Message);
    }

    [Fact]
    public void A_dispose_operation_past_previous_is_refused()
    {
        byte[] file = Fixture("rgba16_every_operation.png");
        RewriteChunk(file, "fcTL", 1, data => data[24] = 3);
        var error = Assert.Throws<InvalidDataException>(() => PngFormat.ReadAnimated(file));
        Assert.Contains("dispose operation 3", error.Message);
    }

    private static int ExpectedSample(byte[] samples, int start, int sample, int bytesPerSample) => bytesPerSample == 1
        ? samples[start + sample]
        : samples[start + sample * 2] << 8 | samples[start + sample * 2 + 1];

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(FixtureFolder, name));

    private static (int Start, int Length) FindChunk(byte[] file, string name, int occurrence)
    {
        int position = 8, seen = 0;
        while (position < file.Length)
        {
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(position));
            if (Encoding.ASCII.GetString(file, position + 4, 4) == name && seen++ == occurrence) return (position, length);
            position += 12 + length;
        }
        throw new InvalidOperationException($"No {name} number {occurrence}.");
    }

    private delegate void ChunkEdit(Span<byte> data);

    private static void RewriteChunk(byte[] file, string name, int occurrence, ChunkEdit edit)
    {
        (int start, int length) = FindChunk(file, name, occurrence);
        edit(file.AsSpan(start + 8, length));
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(start + 8 + length), Crc32.Compute(file.AsSpan(start + 4, 4 + length)));
    }
}
