using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Textures;

namespace Resonite.Assets.Tests;

/// <summary>PngSuite names code the header, and the x files are corrupt.</summary>
public class PngSuiteTests
{
    private static string Folder => Path.Combine(FixtureFiles.Root, "pngsuite");

    private static IEnumerable<string> Names() =>
        Directory.EnumerateFiles(Folder, "*.png").Select(Path.GetFileNameWithoutExtension).Where(name => name != "PngSuite").Order()!;

    public static TheoryData<string> Corrupt() => [.. Names().Where(name => name.StartsWith('x'))];

    public static TheoryData<string> Valid() => [.. Names().Where(name => !name.StartsWith('x'))];

    private static PngImage Read(string name) => PngFormat.Read(Path.Combine(Folder, name + ".png"));

    [Theory]
    [MemberData(nameof(Corrupt))]
    public void Every_corrupt_file_is_refused(string name)
    {
        Exception error = Record.Exception(() => Read(name));
        Assert.True(error is InvalidDataException or NotSupportedException, $"{name}: {error?.GetType().Name ?? "read"}");
    }

    [Theory]
    [MemberData(nameof(Valid))]
    public void Every_valid_file_reads_with_the_header_its_name_gives(string name)
    {
        PngInfo info = Read(name).Info;
        Assert.Equal(name[3] == 'i', info.Interlaced);
        Assert.Equal((PngColourType)(name[4] - '0'), info.ColourType);
        Assert.Equal(int.Parse(name[6..8]), info.BitDepth);
    }

    public static TheoryData<string, string> SameImage()
    {
        var pairs = new TheoryData<string, string>();
        foreach (string name in Names())
        {
            if (name.StartsWith("basi")) pairs.Add(name, "basn" + name[4..]);
            if (name.StartsWith("oi")) pairs.Add(name, "basn" + name[4..]);
            if (name[0] == 's' && name[3] == 'i') pairs.Add(name, name[..3] + "n" + name[4..]);
            if (name.StartsWith('z') && name != "z00n2c08") pairs.Add(name, "z00n2c08");
        }
        return pairs;
    }

    /// <summary>The same image stored two ways must read to the same samples.</summary>
    [Theory]
    [MemberData(nameof(SameImage))]
    public void One_image_stored_two_ways_reads_the_same(string name, string reference) =>
        Assert.True(Read(name).Pixels.SameSamples(Read(reference).Pixels), $"{name} differs from {reference}");
}
