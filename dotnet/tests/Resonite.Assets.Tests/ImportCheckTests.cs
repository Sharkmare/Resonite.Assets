using System.Text.Json;
using Resonite.Assets.ImportChecks;
using Resonite.Assets.Tests.Fixtures;

namespace Resonite.Assets.Tests;

public class ImportCheckTests
{
    private static string PathOf(string name) => Path.Combine(FixtureFiles.Root, ImportCheckFixtures.Directory, name);

    public static TheoryData<string> Cases() => [.. ImportCheckFixtureCatalog.Cases.Select(importCase => importCase.Name)];

    [Theory]
    [MemberData(nameof(Cases))]
    public void ReportsTheCataloguedFindings(string name)
    {
        ImportCheckCase importCase = ImportCheckFixtureCatalog.Cases.Single(candidate => candidate.Name == name);
        ImportCheckReport report = GltfImportCheck.Check(PathOf($"{name}.glb"), OptionsOf(importCase.Options));
        Assert.Equal(
            importCase.Findings.OrderBy(finding => finding.Key, StringComparer.Ordinal),
            report.Findings.Select(finding => KeyValuePair.Create(finding.Id, finding.Count)).OrderBy(finding => finding.Key, StringComparer.Ordinal));
        Assert.Equal(
            importCase.Names.OrderBy(names => names.Key, StringComparer.Ordinal).Select(names => (names.Key, string.Join("|", names.Value))),
            report.Findings.Where(finding => finding.Names.Count > 0).OrderBy(finding => finding.Id, StringComparer.Ordinal).Select(finding => (finding.Id, string.Join("|", finding.Names))));
    }

    private static ImportCheckOptions OptionsOf(ImportCheckCaseOptions options) => new()
    {
        AcceptedStrips = options.AcceptedStrips,
        AcceptStripsBelow = options.AcceptStripsBelow,
        ExpectedMaterials = options.ExpectedMaterials?.ToDictionary(material => material.Key, material => (IReadOnlyCollection<string>)material.Value)
            ?? new Dictionary<string, IReadOnlyCollection<string>>(),
    };

    [Fact]
    public void TheManifestMatchesTheCatalog()
    {
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(PathOf(ImportCheckFixtures.ManifestName)));
        foreach (JsonElement entry in manifest.RootElement.GetProperty("cases").EnumerateArray())
        {
            string input = entry.GetProperty("input").GetString()!;
            JsonElement options = entry.GetProperty("options");
            ImportCheckReport report = GltfImportCheck.Check(PathOf(input), new ImportCheckOptions
            {
                AcceptedStrips = options.TryGetProperty("accept_strips", out JsonElement accepted) ? [.. accepted.EnumerateArray().Select(name => name.GetString()!)] : [],
                AcceptStripsBelow = options.TryGetProperty("accept_strips_below", out JsonElement below) ? below.GetSingle() : 0f,
                ExpectedMaterials = options.TryGetProperty("expect_materials", out JsonElement expected)
                    ? ImportCheckOptions.ReadExpectedMaterials(PathOf(expected.GetString()!))
                    : new Dictionary<string, IReadOnlyCollection<string>>(),
            });
            Assert.Equal(
                entry.GetProperty("findings").EnumerateObject().Select(finding => (finding.Name, finding.Value.GetInt32())),
                report.Findings.Select(finding => (finding.Id, finding.Count)).OrderBy(finding => finding.Id, StringComparer.Ordinal));
        }
    }

    [Fact]
    public void AFixedFindingIsNotReported()
    {
        var options = new ImportCheckOptions { FixedFindings = [GltfImportCheck.MorphTargetWeightsIgnored] };
        Assert.Empty(GltfImportCheck.Check(PathOf("morph_target_weights.glb"), options).Findings);
    }

    [Fact]
    public void AnUnknownFixedFindingIsRefused() =>
        Assert.Throws<ArgumentException>(() => GltfImportCheck.Check(PathOf("clean_triangle.glb"), new ImportCheckOptions { FixedFindings = ["no-such-finding"] }));

    [Fact]
    public void AnUnknownTextureSlotIsRefused() =>
        Assert.Throws<ArgumentException>(() => GltfImportCheck.Check(PathOf("clean_triangle.glb"), new ImportCheckOptions
        {
            ExpectedMaterials = new Dictionary<string, IReadOnlyCollection<string>> { ["Material"] = ["albedo"] },
        }));

    [Fact]
    public void ANegativeStripDistanceIsRefused() =>
        Assert.Throws<ArgumentException>(() => GltfImportCheck.Check(PathOf("faint_blendshape.glb"), new ImportCheckOptions { AcceptStripsBelow = -1f }));

    // Accepting below the shape's own delta keeps it reported: the distance is a bound, not a switch.
    [Fact]
    public void AStripDistanceUnderTheShapeAcceptsNothing() =>
        Assert.Single(GltfImportCheck.Check(PathOf("faint_blendshape.glb"), new ImportCheckOptions { AcceptStripsBelow = 0.0008f }).Findings);

    [Fact]
    public void ExpectedMaterialsMustBeAnObjectOfSlotArrays()
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory("resonite-assets-expected-").FullName, "expected.json");
        File.WriteAllText(path, """{"Material": "baseColor"}""");
        Assert.Throws<InvalidDataException>(() => ImportCheckOptions.ReadExpectedMaterials(path));
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void ImportingColoursReportsTheDoubleLinearisation()
    {
        ImportCheckReport report = GltfImportCheck.Check(PathOf("vertex_colours.glb"), new ImportCheckOptions { ImportVertexColours = true });
        Assert.Equal([(GltfImportCheck.VertexColoursLinearisedTwice, 4)], report.Findings.Select(finding => (finding.Id, finding.Count)));
    }

    [Fact]
    public void BlockersSayTheFileDoesNotImport()
    {
        Assert.False(GltfImportCheck.Check(PathOf("negative_texcoord.glb")).ImportsAtAll);
        Assert.True(GltfImportCheck.Check(PathOf("faint_blendshape.glb")).ImportsAtAll);
    }

    [Fact]
    public void AnFbxChannelWithInBetweensAndAShapeWithoutNormalsAreCounted()
    {
        ImportCheckReport inBetween = FbxImportCheck.Check(FixtureFiles.PathOf("fbx/synthetic_in_between.fbx"));
        ImportCheckReport withoutNormals = FbxImportCheck.Check(FixtureFiles.PathOf("fbx/synthetic_shape_without_normals.fbx"));

        ImportFinding split = Assert.Single(inBetween.Findings);
        Assert.Equal((FbxImportCheck.InBetweenShapesSplit, 1, "Face/Smile"), (split.Id, split.Count, Assert.Single(split.Names)));
        ImportFinding dropped = Assert.Single(withoutNormals.Findings);
        Assert.Equal((FbxImportCheck.ShapeWithoutNormalsDropped, 1, "Face/Blink.Blink"), (dropped.Id, dropped.Count, Assert.Single(dropped.Names)));
        Assert.Empty(FbxImportCheck.Check(FixtureFiles.PathOf("fbx/synthetic_in_between.fbx"), new ImportCheckOptions { FixedFindings = [FbxImportCheck.InBetweenShapesSplit] }).Findings);
    }

    private static (string Id, int Count, string Names)[] FbxSummary(string name, ImportCheckOptions? options = null) =>
        [.. FbxImportCheck.Check(FixtureFiles.PathOf($"fbx/{name}.fbx"), options).Findings.Select(finding => (finding.Id, finding.Count, string.Join(",", finding.Names)))];

    [Fact]
    public void An_fbx_file_reports_renamed_duplicate_and_empty_shapes_under_their_imported_names()
    {
        Assert.Equal([(FbxImportCheck.BlendshapeRenamed, 2, "Shapes/Raise,Shapes/Widen")], FbxSummary("blender_shape_keys"));
        Assert.Equal(
            [
                (GltfImportCheck.EmptyBlendshapeStripped, 1, "Face/Still.Still"),
                (GltfImportCheck.DuplicateBlendshapeName, 1, ""),
                (FbxImportCheck.BlendshapeRenamed, 4, "Face/Open,Face/Smile,Face/Smile,Face/Still"),
            ],
            FbxSummary("synthetic_blendshape_findings"));
        (string, int, string)[] accepted = [(GltfImportCheck.DuplicateBlendshapeName, 1, ""), (FbxImportCheck.BlendshapeRenamed, 4, "Face/Open,Face/Smile,Face/Smile,Face/Still")];
        Assert.Equal(accepted, FbxSummary("synthetic_blendshape_findings", new ImportCheckOptions { AcceptedStrips = ["Still.Still"] }));
        Assert.Equal(accepted, FbxSummary("synthetic_blendshape_findings", new ImportCheckOptions { AcceptStripsBelow = 0.0005f }));
    }

    [Fact]
    public void An_fbx_file_reports_five_influences_and_mirrored_nodes()
    {
        Assert.Equal([(GltfImportCheck.BoneInfluencesOver4, 1, "")], FbxSummary("synthetic_five_influences"));
        Assert.Equal([(GltfImportCheck.NegativeScaleNode, 2, "Mirror,Depth Mirror")], FbxSummary("synthetic_mirrored_nodes"));
        Assert.Empty(FbxSummary("blender_skinned"));
    }

    [Fact]
    public void An_fbx_file_reports_each_animation_stack_that_holds_transform_keys_by_its_name()
    {
        Assert.Equal([(FbxImportCheck.AnimationTimeScaled, 1, "Wave")], FbxSummary("scene_animation"));
        Assert.Equal([(FbxImportCheck.AnimationTimeScaled, 2, "First,Second")], FbxSummary("scene_two_stacks"));
        Assert.Empty(FbxSummary("scene_blendshape"));
        Assert.Empty(FbxSummary("scene_animation", new ImportCheckOptions { FixedFindings = [FbxImportCheck.AnimationTimeScaled] }));
        Assert.Empty(FbxSummary("scene_transforms"));
    }

    [Fact]
    public void The_fbx_check_refuses_unknown_texture_slots_and_ids()
    {
        string path = FixtureFiles.PathOf("fbx/blender_shape_keys.fbx");
        Assert.Throws<ArgumentException>(() => FbxImportCheck.Check(path, new ImportCheckOptions { ExpectedMaterials = new Dictionary<string, IReadOnlyCollection<string>> { ["Body"] = ["no-such-slot"] } }));
        Assert.Throws<ArgumentException>(() => FbxImportCheck.Check(path, new ImportCheckOptions { FixedFindings = ["no-such-finding"] }));
    }

    [Fact]
    public void EveryFindingIsCatalogued()
    {
        using JsonDocument catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureFiles.Root, "..", "catalog", "import_findings.json")));
        string[] catalogued = [.. catalog.RootElement.GetProperty("findings").EnumerateArray().Select(finding => finding.GetProperty("id").GetString()!)];
        Assert.Equal(catalogued.Order(StringComparer.Ordinal), BlendImportCheck.AllFindingIds.Order(StringComparer.Ordinal));
    }
}
