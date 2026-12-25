using Resonite.Assets.Animations;
using Resonite.Assets.Binary;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;
using Resonite.Assets.Values;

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

    public static TheoryData<string> FailingPathWrites => ["animation.animj", "animation.animx", "tree.brson", "mesh.meshx"];

    [Theory]
    [MemberData(nameof(FailingPathWrites))]
    public void A_path_write_that_fails_keeps_the_old_file(string name)
    {
        string target = Path.Combine(folder, name);
        File.WriteAllText(target, "old");
        var animation = new Animation { GlobalDuration = -1 };
        animation.Tracks.Add(null!);
        var tree = new DataTreeDictionary();
        tree.Add("Null\0Character", DataTreeValue.Null);

        Assert.ThrowsAny<Exception>(() =>
        {
            switch (Path.GetExtension(name))
            {
                case ".animj": AnimJFormat.Write(target, animation); break;
                case ".animx": AnimXFormat.Write(target, animation); break;
                case ".brson": DataTreeFile.Write(target, tree); break;
                default: MeshXFormat.Write(target, new Mesh { Positions = new Float3[1], Normals = new Float3[2] }); break;
            }
        });

        Assert.Equal("old", File.ReadAllText(target));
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
