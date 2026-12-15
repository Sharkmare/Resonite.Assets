#if ENGINE
using Elements.Assets;
using Resonite.Assets.Textures;

namespace Resonite.Assets.EngineTests;

// Loads each DDS fixture with the engine's Bitmap2D.Load, mips kept as the variant generator keeps them, and compares
// the format and every level's bytes with the file's own payload.
public class DdsEngineTests
{
    public static TheoryData<string> Files() => Fixtures.Files("dds", "*.dds");

    private static List<string> Mismatches(string path)
    {
        DdsPayloads payloads = DdsFormat.LevelPayloads(File.ReadAllBytes(path));
        Bitmap2D bitmap = Bitmap2D.Load(path, null);
        var mismatches = new List<string>();
        if (bitmap.Format.ToString() != payloads.Storage.EngineFormat())
            mismatches.Add($"engine format {bitmap.Format}, file {payloads.Storage.EngineFormat()}");
        if (bitmap.MipMapLevels != payloads.Levels.Count)
            mismatches.Add($"engine has {bitmap.MipMapLevels} levels, file {payloads.Levels.Count}");
        for (int level = 0; level < Math.Min(bitmap.MipMapLevels, payloads.Levels.Count); level++)
        {
            DdsLevelPayload expected = payloads.Levels[level];
            var size = bitmap.MipMapSize(level);
            ReadOnlySpan<byte> engineBytes = bitmap.RawData.Slice(bitmap.MipmapByteOrigin(level), bitmap.MipmapTotalBytes(level));
            if (size.x != expected.Width || size.y != expected.Height)
                mismatches.Add($"level {level}: engine {size.x}x{size.y}, file {expected.Width}x{expected.Height}");
            else if (!engineBytes.SequenceEqual(expected.Bytes.Span))
                mismatches.Add($"level {level}: bytes differ");
        }
        return mismatches;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void The_engine_decodes_every_level_byte_for_byte(string path)
    {
        Assert.Empty(Mismatches(path));
    }

    // The comparison can fail: a chain cut short goes through the engine's FreeImage fallback, which keeps one level.
    [Fact]
    public void A_partial_chain_loses_its_mips_in_the_engine()
    {
        byte[] whole = File.ReadAllBytes(Fixtures.PathOf("dds/box_srgb.dds"));
        byte[] partial = (byte[])whole.Clone();
        partial[28] = 2;
        string path = Path.Combine(Directory.CreateTempSubdirectory("resonite-assets-dds-").FullName, "partial.dds");
        File.WriteAllBytes(path, partial);
        Assert.Contains(Mismatches(path), mismatch => mismatch.Contains("levels"));
    }
}
#endif
