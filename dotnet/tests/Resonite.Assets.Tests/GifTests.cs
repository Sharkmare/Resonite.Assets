using System.Text.Json;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

public class GifTests
{
    private static string FixtureFolder => Path.Combine(FixtureFiles.Root, "gif");

    public sealed record FixtureCase(string File, string Expected, int Width, int Height, int Frames, int[] Delays, int Plays, string Version, string Source);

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

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(FixtureFolder, name));

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Every_fixture_frame_matches_its_expected_canvas_exactly(string name)
    {
        FixtureCase fixture = LoadCases().Single(candidate => candidate.File == name);
        GifImage gif = GifFormat.Read(Path.Combine(FixtureFolder, fixture.File));
        AnimatedImage animation = gif.Animation;
        Assert.Equal((fixture.Width, fixture.Height, fixture.Frames), (animation.Width, animation.Height, animation.Frames.Count));
        Assert.Equal(fixture.Plays, animation.LoopCount);
        Assert.Equal(fixture.Version, gif.Info.Version);
        Assert.Equal(fixture.Delays.Select(delay => FrameDelay.FromCentiseconds(delay)), animation.Frames.Select(frame => frame.Delay));
        byte[] expected = File.ReadAllBytes(Path.Combine(FixtureFolder, fixture.Expected));
        int frameBytes = fixture.Width * fixture.Height * 4;
        Assert.Equal(frameBytes * fixture.Frames, expected.Length);
        for (int index = 0; index < fixture.Frames; index++)
        {
            PixelImage canvas = animation.Frames[index].Canvas;
            Assert.Equal((PixelLayout.Rgba, 8), (canvas.Layout, canvas.BitDepth));
            Assert.True(expected.AsSpan(index * frameBytes, frameBytes).SequenceEqual(canvas.Samples), $"{name} frame {index} differs from its expected canvas");
        }
    }

    [Fact]
    public void Controls_report_each_frame_as_the_file_stores_it()
    {
        GifImage gif = GifFormat.Read(Fixture("all_dispose_and_transparency.gif"));
        Assert.Equal([GifDispose.Unspecified, GifDispose.RestoreToPrevious, GifDispose.RestoreToBackground, GifDispose.DoNotDispose, GifDispose.Unspecified],
            gif.Controls.Select(control => control.Dispose));
        Assert.Equal(5, gif.Controls[4].DisposeValue);
        Assert.Equal([null, 3, 0, 7, 1], gif.Controls.Select(control => control.TransparentIndex));
        Assert.Equal((3, 2, 9, 7), (gif.Controls[1].X, gif.Controls[1].Y, gif.Controls[1].Width, gif.Controls[1].Height));
        Assert.Equal(3, gif.Info.NetscapeLoopCount);
        Assert.Equal(65535, gif.Controls[3].DelayCentiseconds);
        Assert.True(GifFormat.Read(Fixture("interlaced_thirteen_rows.gif")).Controls[0].Interlaced);
        Assert.True(GifFormat.Read(Fixture("local_palettes.gif")).Controls[1].LocalPalette);
    }

    [Fact]
    public void Comments_and_the_screen_descriptor_are_kept_as_metadata()
    {
        GifInfo info = GifFormat.Read(Fixture("extensions_are_skipped.gif")).Info;
        Assert.Equal(["hello"], info.Comments);
        Assert.Equal(1, info.NetscapeLoopCount);
        Assert.Equal((8, 8), (info.Width, info.Height));
        Assert.Null(GifFormat.Read(Fixture("no_global_table.gif")).Info.GlobalPalette);
    }

    [Fact]
    public void A_file_without_a_trailer_still_reads_when_it_ends_between_blocks()
    {
        byte[] file = Fixture("single_global_palette.gif");
        Assert.Equal(0x3B, file[^1]);
        Assert.Single(GifFormat.Read(file[..^1]).Animation.Frames);
    }

    [Theory]
    [InlineData("GIF89b", "does not start with")]
    public void A_wrong_signature_is_refused(string signature, string reason)
    {
        byte[] file = Fixture("single_global_palette.gif");
        System.Text.Encoding.ASCII.GetBytes(signature).CopyTo(file, 0);
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => GifFormat.Read(file)).Message);
    }

    [Fact]
    public void A_file_cut_inside_its_image_data_is_refused()
    {
        byte[] file = Fixture("noise_fills_the_code_table.gif");
        var error = Assert.Throws<InvalidDataException>(() => GifFormat.Read(file[..(file.Length / 2)]));
        Assert.Contains("ends inside", error.Message);
    }

    [Fact]
    public void Image_data_that_stops_early_is_refused_with_its_pixel_counts()
    {
        byte[] file = Fixture("runs_use_the_repeat_code.gif");
        int endOfData = Array.LastIndexOf(file, (byte)0x3B) - 1;
        file[endOfData - 2] = 0x01;
        var error = Assert.Throws<InvalidDataException>(() => GifFormat.Read(file));
        Assert.Contains("of its 4096 pixels", error.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    public void A_frame_outside_the_logical_screen_is_refused(int shiftedLeft)
    {
        byte[] file = Fixture("all_dispose_and_transparency.gif");
        int descriptor = Array.IndexOf(file, (byte)0x2C, 6 + 7 + 24);
        file[descriptor + 1] = (byte)shiftedLeft;
        var error = Assert.Throws<InvalidDataException>(() => GifFormat.Read(file));
        Assert.Contains("outside the 20x14 logical screen", error.Message);
    }

    [Fact]
    public void A_colour_past_the_table_is_refused()
    {
        byte[] file = [.. "GIF89a"u8, 2, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 255, 255, 255, 0x2C, 0, 0, 0, 0, 2, 0, 1, 0, 0, 3, 2, 0x58, 0x90, 0, 0x3B];
        var error = Assert.Throws<InvalidDataException>(() => GifFormat.Read(file));
        Assert.Contains("uses colour 5, and its table holds 2", error.Message);
    }

    [Fact]
    public void A_file_with_no_image_is_refused()
    {
        byte[] header = Fixture("single_global_palette.gif")[..(6 + 7 + 3 * 16)];
        var error = Assert.Throws<InvalidDataException>(() => GifFormat.Read([.. header, 0x3B]));
        Assert.Contains("holds no image", error.Message);
    }

    [Fact]
    public void A_byte_that_starts_no_block_is_refused()
    {
        byte[] header = Fixture("single_global_palette.gif")[..(6 + 7 + 3 * 16)];
        var error = Assert.Throws<InvalidDataException>(() => GifFormat.Read([.. header, 0x55]));
        Assert.Contains("not a block introducer", error.Message);
    }

    [Fact]
    public void A_decoded_gif_packs_into_an_atlas_with_its_own_delays()
    {
        GifImage gif = GifFormat.Read(Fixture("pillow_four_frames.gif"));
        AnimationAtlas atlas = AnimationAtlas.Pack(gif.Animation);
        Assert.Equal(FrameDelay.FromCentiseconds(24), atlas.Timing.Total);
        Assert.Equal(4, atlas.FrameCount);
    }
}
