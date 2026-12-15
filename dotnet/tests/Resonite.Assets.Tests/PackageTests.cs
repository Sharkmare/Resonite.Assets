using System.Text.Json.Nodes;
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;
using Resonite.Assets.Packages;
using Resonite.Assets.Tests.Fixtures;

namespace Resonite.Assets.Tests;

public class PackageTests
{
    [Fact]
    public void Written_package_reads_back_tree_assets_metadata_and_variants()
    {
        byte[] mesh = MeshXFormat.ToArray(FixtureCatalog.Meshes["triangle"](), AssetEncoding.Lz4);
        DataTreeDictionary tree = FixtureCatalog.DataTrees["every_value_kind"]();
        using var archive = new MemoryStream();
        string meshSignature;
        using (var writer = new ResonitePackageWriter(archive))
        {
            meshSignature = writer.WriteAsset(mesh);
            Assert.Equal(meshSignature, writer.WriteAsset(mesh));
            writer.WriteMetadata(meshSignature, "mesh", new JsonObject { ["vertexCount"] = 3 });
            writer.WriteVariant(meshSignature, "lod1", mesh);
            writer.WriteMainObject(tree, "Triangle", new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc));
        }

        archive.Position = 0;
        using ResonitePackage package = ResonitePackage.Open(archive);

        Assert.Equal(64, meshSignature.Length);
        Assert.Equal(meshSignature, meshSignature.ToLowerInvariant());
        Assert.Equal(mesh, package.ReadAsset(meshSignature));
        Assert.Equal("mesh", package.ReadMetadata(meshSignature)!.Value.Kind);
        Assert.Equal(["lod1"], package.VariantsOf(meshSignature));
        Assert.Equal("Triangle", package.ReadRecord()["name"]!.GetValue<string>());
        Assert.Equal(Bson.Write(tree), Bson.Write(package.ReadMainTree()));
        Assert.Equal(2, package.AssetSignatures.Count);
        JsonArray manifest = package.ReadRecord()["assetManifest"]!.AsArray();
        Assert.Equal(meshSignature, Assert.Single(manifest)!["hash"]!.GetValue<string>());
        Assert.Equal(mesh.Length, manifest[0]!["bytes"]!.GetValue<long>());
    }

    [Theory]
    [InlineData("packdb:///abc", "abc")]
    [InlineData("packdb:///abc.meshx", "abc")]
    [InlineData("packdb:///", null)]
    public void Asset_url_names_its_signature(string url, string? signature)
    {
        Assert.Equal(signature, PackageLayout.SignatureFromUrl(url));
    }
}
