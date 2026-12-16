using System.Text.Json;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

public class WebPTests
{
    private static string FixtureFolder => Path.Combine(FixtureFiles.Root, "webp");

    public sealed record FixtureCase(string File, string Expected, int Width, int Height, int Frames, int[] Delays, int LoopCount, string Source, bool Alpha, bool Lossless);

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

    private static byte[] Rgba(PixelImage image)
    {
        if (image.Layout == PixelLayout.Rgba) return image.Samples;
        var rgba = new byte[image.Width * image.Height * 4];
        for (int pixel = 0; pixel < image.Width * image.Height; pixel++)
        {
            Array.Copy(image.Samples, pixel * 3, rgba, pixel * 4, 3);
            rgba[pixel * 4 + 3] = 255;
        }
        return rgba;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Every_fixture_decodes_to_its_expected_pixels_exactly(string name)
    {
        FixtureCase fixture = LoadCases().Single(candidate => candidate.File == name);
        WebPImage webp = WebPFormat.Read(Path.Combine(FixtureFolder, fixture.File));
        byte[] expected = File.ReadAllBytes(Path.Combine(FixtureFolder, fixture.Expected));
        int frameBytes = fixture.Width * fixture.Height * 4;
        Assert.Equal(frameBytes * fixture.Frames, expected.Length);
        if (fixture.Frames == 1 && webp.Animation == null)
        {
            PixelImage still = webp.Still!;
            Assert.Equal((fixture.Width, fixture.Height), (still.Width, still.Height));
            Assert.Equal(fixture.Alpha, still.HasAlpha);
            Assert.True(expected.AsSpan().SequenceEqual(Rgba(still)), $"{name} differs from its expected pixels");
            return;
        }
        AnimatedImage animation = webp.Animation!;
        Assert.Equal((fixture.Width, fixture.Height, fixture.Frames), (animation.Width, animation.Height, animation.Frames.Count));
        Assert.Equal(fixture.LoopCount, animation.LoopCount);
        Assert.Equal(fixture.Delays.Select(delay => FrameDelay.FromMilliseconds(delay)), animation.Frames.Select(frame => frame.Delay));
        for (int index = 0; index < fixture.Frames; index++)
            Assert.True(expected.AsSpan(index * frameBytes, frameBytes).SequenceEqual(animation.Frames[index].Canvas.Samples), $"{name} frame {index} differs from its expected canvas");
    }

    [Fact]
    public void A_still_reports_that_it_is_lossless_and_has_no_controls()
    {
        WebPImage webp = WebPFormat.Read(Fixture("gradient_method_6.webp"));
        Assert.Equal(WebPCompression.Lossless, webp.StillCompression);
        Assert.Empty(webp.Controls);
        Assert.False(webp.Info.IsAnimated);
    }

    [Fact]
    public void Metadata_chunks_are_kept_as_stored()
    {
        WebPInfo info = WebPFormat.Read(Fixture("metadata.webp")).Info;
        Assert.Equal("profile bytes"u8.ToArray(), info.IccProfile);
        Assert.Equal("exif bytes"u8.ToArray(), info.Exif);
        Assert.Equal("<x:xmpmeta/>"u8.ToArray(), info.Xmp);
        Assert.Equal((32, 32), (info.CanvasWidth, info.CanvasHeight));
    }

    [Fact]
    public void An_animation_reports_each_frame_as_the_file_stores_it()
    {
        WebPImage webp = WebPFormat.Read(Fixture("animation_with_alpha.webp"));
        Assert.True(webp.Info.IsAnimated);
        Assert.NotNull(webp.Info.BackgroundBgra);
        Assert.Equal(webp.Animation!.Frames.Count, webp.Controls.Count);
        Assert.All(webp.Controls, control => Assert.Equal(WebPCompression.Lossless, control.Compression));
        Assert.All(webp.Controls, control => Assert.True(control.X % 2 == 0 && control.Y % 2 == 0));
        Assert.Equal([30, 30, 60, 90, 120], webp.Controls.Select(control => control.DurationMilliseconds));
    }

    [Fact]
    public void A_file_that_is_not_riff_webp_is_refused()
    {
        Assert.False(WebPFormat.IsWebP("RIFF\0\0\0\0WAVE"u8));
        Assert.Throws<InvalidDataException>(() => WebPFormat.Read("RIFF\0\0\0\0WAVEdata"u8.ToArray()));
    }

    [Fact]
    public void A_truncated_lossless_stream_is_refused_rather_than_padded()
    {
        byte[] file = Fixture("noise_rgb.webp");
        byte[] cut = file[..(file.Length / 2)];
        Assert.Throws<InvalidDataException>(() => WebPFormat.Read(cut));
    }

    [Fact]
    public void A_wrong_lossless_signature_or_version_is_refused()
    {
        byte[] file = Fixture("one_by_one.webp");
        int start = 20;
        Assert.Equal(0x2F, file[start]);
        byte[] badSignature = (byte[])file.Clone();
        badSignature[start] = 0x2E;
        Assert.Throws<InvalidDataException>(() => WebPFormat.Read(badSignature));
        byte[] badVersion = (byte[])file.Clone();
        badVersion[start + 4] |= 0x20;
        Assert.Throws<InvalidDataException>(() => WebPFormat.Read(badVersion));
    }

    [Fact]
    public void A_lossy_still_reports_that_it_is_lossy_and_alpha_comes_from_its_chunk()
    {
        Assert.Equal(WebPCompression.Lossy, WebPFormat.Read(Fixture("lossy_gradient_quality_90.webp")).StillCompression);
        Assert.Equal(PixelLayout.Rgb, WebPFormat.Read(Fixture("lossy_gradient_quality_90.webp")).Still!.Layout);
        Assert.Equal(PixelLayout.Rgba, WebPFormat.Read(Fixture("lossy_with_alpha.webp")).Still!.Layout);
        WebPImage animation = WebPFormat.Read(Fixture("animation_lossy_with_alpha.webp"));
        Assert.All(animation.Controls, control => Assert.True(control.HasAlphaChunk && control.Compression == WebPCompression.Lossy));
    }

    private const int SyntheticChunkStart = 20;

    [Fact]
    public void A_lossy_frame_that_is_not_a_key_frame_is_refused()
    {
        byte[] damaged = (byte[])Fixture("synthetic_16x16_1_partitions_normal_filter.webp").Clone();
        damaged[SyntheticChunkStart] |= 1;
        Assert.Throws<InvalidDataException>(() => WebPFormat.Read(damaged));
    }

    [Fact]
    public void A_lossy_frame_without_its_start_code_is_refused()
    {
        byte[] damaged = (byte[])Fixture("synthetic_16x16_1_partitions_normal_filter.webp").Clone();
        damaged[SyntheticChunkStart + 3] = 0x00;
        Assert.Throws<InvalidDataException>(() => WebPFormat.Read(damaged));
    }

    [Fact]
    public void A_lossy_frame_of_size_zero_is_refused()
    {
        byte[] damaged = (byte[])Fixture("synthetic_16x16_1_partitions_normal_filter.webp").Clone();
        damaged[SyntheticChunkStart + 6] = 0x00;
        damaged[SyntheticChunkStart + 7] = 0x00;
        Assert.Throws<InvalidDataException>(() => WebPFormat.Read(damaged));
    }

    [Fact]
    public void A_first_partition_longer_than_the_chunk_is_refused()
    {
        byte[] damaged = (byte[])Fixture("synthetic_16x16_1_partitions_normal_filter.webp").Clone();
        damaged[SyntheticChunkStart + 2] = 0xFF;
        Assert.Throws<InvalidDataException>(() => WebPFormat.Read(damaged));
    }

    [Fact]
    public void A_truncated_lossy_stream_is_refused()
    {
        byte[] file = Fixture("lossy_noise_quality_75.webp");
        byte[] cut = file[..(file.Length / 2)];
        Assert.Throws<InvalidDataException>(() => WebPFormat.Read(cut));
    }

    [Fact]
    public void An_alpha_chunk_with_an_unknown_compression_or_too_few_bytes_is_refused()
    {
        byte[] raw = Fixture("synthetic_alpha_filter_0_raw.webp");
        int alphaHeader = Array.IndexOf(raw, (byte)'A', 12);
        while (!(raw[alphaHeader] == 'A' && raw[alphaHeader + 1] == 'L' && raw[alphaHeader + 2] == 'P' && raw[alphaHeader + 3] == 'H')) alphaHeader = Array.IndexOf(raw, (byte)'A', alphaHeader + 1);
        byte[] unknown = (byte[])raw.Clone();
        unknown[alphaHeader + 8] = 0x02;
        Assert.Throws<InvalidDataException>(() => WebPFormat.Read(unknown));
        byte[] shortened = (byte[])raw.Clone();
        shortened[alphaHeader + 4] = 10;
        Assert.ThrowsAny<InvalidDataException>(() => WebPFormat.Read(shortened));
    }

    [Fact]
    public void An_animation_atlas_packs_from_the_decoded_frames()
    {
        WebPImage webp = WebPFormat.Read(Fixture("animation_opaque.webp"));
        AnimationAtlas atlas = AnimationAtlas.Pack(webp.Animation!);
        Assert.Equal(5, atlas.FrameCount);
    }
}
