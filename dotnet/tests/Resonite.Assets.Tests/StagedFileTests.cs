using Resonite.Assets.Binary;

namespace Resonite.Assets.Tests;

public sealed class StagedFileTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("resonite-assets-staged-").FullName;

    [Fact]
    public void A_write_replaces_the_target_and_leaves_nothing_else()
    {
        string target = Path.Combine(folder, "asset.bin");
        File.WriteAllText(target, "old");

        StagedFile.Write(target, staged =>
        {
            Assert.Equal(".bin", Path.GetExtension(staged));
            File.WriteAllText(staged, "new");
        });

        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal([target], Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void A_write_that_throws_keeps_the_old_target_and_leaves_nothing_else()
    {
        string target = Path.Combine(folder, "asset.bin");
        File.WriteAllText(target, "old");

        Assert.Throws<InvalidDataException>(() => StagedFile.Write(target, staged =>
        {
            File.WriteAllText(staged, "half");
            throw new InvalidDataException("refused");
        }));

        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal([target], Directory.GetFileSystemEntries(folder));
    }

    public void Dispose() => Directory.Delete(folder, recursive: true);
}
