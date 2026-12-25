using System.IO.Compression;
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;
using Resonite.Assets.Packages;
using Resonite.Assets.Tests.Fixtures;

namespace Resonite.Assets.Tests;

public sealed class PackageFolderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("resonite-assets-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_extract_that_fails_part_way_leaves_the_target_as_it_was(bool targetExists)
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "R-Main.record", "{}");
            WriteEntry(zip, "R-Zlast.record", "not json");
        }
        string extracted = Path.Combine(_folder, "extracted");
        if (targetExists)
        {
            Directory.CreateDirectory(extracted);
            File.WriteAllText(Path.Combine(extracted, "R-Main.record"), "old");
        }

        using ResonitePackage package = ResonitePackage.Open(new MemoryStream(bytes.ToArray()));
        Assert.ThrowsAny<Exception>(() => PackageFolder.Extract(package, extracted));

        string[] left = [.. Directory.GetFileSystemEntries(_folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(_folder, path))];
        Assert.Equal(targetExists ? ["extracted", Path.Combine("extracted", "R-Main.record")] : [], left);
        if (targetExists)
            Assert.Equal("old", File.ReadAllText(Path.Combine(extracted, "R-Main.record")));
    }

    private static void WriteEntry(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(text);
    }

    [Fact]
    public void Edited_tree_is_packed_with_the_assets_records_and_manifest_kept()
    {
        byte[] mesh = MeshXFormat.ToArray(FixtureCatalog.Meshes["triangle"](), AssetEncoding.Lz4);
        byte[] original = FixtureCatalog.Package();
        string extracted = Path.Combine(_folder, "extracted");
        using (ResonitePackage package = ResonitePackage.Open(new MemoryStream(original)))
            PackageFolder.Extract(package, extracted);

        string treePath = Path.Combine(extracted, PackageFolder.MainTreeFile);
        var tree = (DataTreeDictionary)DataTreeJson.Parse(File.ReadAllText(treePath));
        tree.Add("Edited", new DataTreeValue("yes"));
        File.WriteAllText(treePath, DataTreeJson.ToJson(tree));

        using ResonitePackage repacked = ResonitePackage.Open(new MemoryStream(Pack(extracted)));
        using ResonitePackage before = ResonitePackage.Open(new MemoryStream(original));
        Assert.Equal(Bson.Write(tree), Bson.Write(repacked.ReadMainTree()));
        Assert.Equal(mesh, repacked.ReadAsset(PackageLayout.Signature(mesh)));
        Assert.Equal(before.ReadRecord()["assetManifest"]!.ToJsonString(), repacked.ReadRecord()["assetManifest"]!.ToJsonString());
        Assert.Equal(before.ReadRecord()["creationTime"]!.ToJsonString(), repacked.ReadRecord()["creationTime"]!.ToJsonString());
        Assert.NotEqual(before.MainAssetSignature(), repacked.MainAssetSignature());
        Assert.Equal(2, repacked.AssetSignatures.Count);
        Assert.Equal(["lod1"], repacked.VariantsOf(PackageLayout.Signature(mesh)));
        Assert.Equal("mesh", repacked.ReadMetadata(PackageLayout.Signature(mesh))!.Value.Kind);
    }

    [Fact]
    public void Unedited_folder_without_tree_json_packs_the_same_main_asset()
    {
        string extracted = Path.Combine(_folder, "extracted");
        using (ResonitePackage package = ResonitePackage.Open(new MemoryStream(FixtureCatalog.Package())))
            PackageFolder.Extract(package, extracted);
        File.Delete(Path.Combine(extracted, PackageFolder.MainTreeFile));

        using ResonitePackage before = ResonitePackage.Open(new MemoryStream(FixtureCatalog.Package()));
        using ResonitePackage repacked = ResonitePackage.Open(new MemoryStream(Pack(extracted)));
        Assert.Equal(before.MainAssetSignature(), repacked.MainAssetSignature());
    }

    [Fact]
    public void Changed_asset_bytes_are_refused()
    {
        byte[] mesh = MeshXFormat.ToArray(FixtureCatalog.Meshes["triangle"](), AssetEncoding.Lz4);
        string extracted = Path.Combine(_folder, "extracted");
        using (ResonitePackage package = ResonitePackage.Open(new MemoryStream(FixtureCatalog.Package())))
            PackageFolder.Extract(package, extracted);
        File.WriteAllBytes(Path.Combine(extracted, PackageLayout.AssetsFolder, PackageLayout.Signature(mesh)), [9, 9, 9]);

        Assert.Throws<InvalidDataException>(() => Pack(extracted));
    }

    [Fact]
    public void Fixture_folder_packs_to_the_golden_tree()
    {
        using ResonitePackage packed = ResonitePackage.Open(new MemoryStream(Pack(FixtureFiles.PathOf("package"))));

        Assert.Equal(File.ReadAllBytes(FixtureFiles.PathOf("datatree/every_value_kind.bson")), Bson.Write(packed.ReadMainTree()));
    }

    private static byte[] Pack(string folder)
    {
        using var output = new MemoryStream();
        PackageFolder.Pack(folder, output);
        return output.ToArray();
    }
}
