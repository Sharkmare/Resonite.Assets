using System.Text.Json.Nodes;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Unity;

namespace Resonite.Assets.Tests;

/// <summary>build_unity_fixtures.py writes each fixtures/unity outline from the tree it emitted the file from.</summary>
public class UnityTests
{
    private static JsonNode Manifest() => JsonNode.Parse(File.ReadAllText(FixtureFiles.PathOf("unity/cases.json")))!;

    public static TheoryData<string> Packages() => [.. Manifest()["packages"]!.AsArray().Select(entry => entry!["input"]!.GetValue<string>())];

    public static TheoryData<string> YamlFiles() => [.. Manifest()["yaml"]!.AsArray().Select(entry => entry!["file"]!.GetValue<string>())];

    public static TheoryData<string> Materials() => [.. Manifest()["materials"]!.AsArray().Select(entry => entry!["file"]!.GetValue<string>())];

    public static TheoryData<string> TextureImporters() => [.. Manifest()["texture_importers"]!.AsArray().Select(entry => entry!["file"]!.GetValue<string>())];

    public static TheoryData<string> HumanDescriptions() => [.. Manifest()["human_descriptions"]!.AsArray().Select(entry => entry!["file"]!.GetValue<string>())];

    public static TheoryData<string> Meshes() => [.. Manifest()["meshes"]!.AsArray().Select(entry => entry!["file"]!.GetValue<string>())];

    public static TheoryData<string> UnityMadeMeshes() => [.. Manifest()["unity_made_meshes"]!.AsArray().Select(entry => entry!["file"]!.GetValue<string>())];

    public static TheoryData<string> UnityMadeCompressedMeshes() => [.. Manifest()["unity_made_compressed_meshes"]!.AsArray().Select(entry => entry!["file"]!.GetValue<string>())];

    public static TheoryData<string> MalformedMeshes() => [.. Manifest()["malformed_meshes"]!.AsArray().Select(entry => entry!.GetValue<string>())];

    public static TheoryData<string> MalformedHumanDescriptions() => [.. Manifest()["malformed_human_descriptions"]!.AsArray().Select(entry => entry!.GetValue<string>())];

    public static TheoryData<string> MalformedTextureImporters() => [.. Manifest()["malformed_texture_importers"]!.AsArray().Select(entry => entry!.GetValue<string>())];

    public static TheoryData<string> MalformedMaterials() => [.. Manifest()["malformed_materials"]!.AsArray().Select(entry => entry!.GetValue<string>())];

    public static TheoryData<string> MalformedPackages() => [.. Manifest()["malformed_packages"]!.AsArray().Select(entry => entry!.GetValue<string>())];

    public static TheoryData<string> MalformedYaml() => [.. Manifest()["malformed_yaml"]!.AsArray().Select(entry => entry!.GetValue<string>())];

    private static JsonNode Case(string list, string key, string value) =>
        Manifest()[list]!.AsArray().Single(entry => entry![key]!.GetValue<string>() == value)!;

    [Theory]
    [MemberData(nameof(Packages))]
    public void A_package_lists_every_entry_with_its_path_and_hashes(string input)
    {
        JsonNode expected = JsonNode.Parse(File.ReadAllText(FixtureFiles.PathOf("unity/" + Case("packages", "input", input)["outline"]!.GetValue<string>())))!;
        UnityPackage package = UnityPackage.Read(FixtureFiles.PathOf("unity/" + input), UnityPackageAssetBytes.None);
        Assert.Equal(expected.ToJsonString(), UnityJson.Package(package).ToJsonString());
    }

    [Theory]
    [MemberData(nameof(YamlFiles))]
    public void A_yaml_file_reads_as_the_tree_it_was_written_from(string file)
    {
        JsonNode entry = Case("yaml", "file", file);
        string path = FixtureFiles.PathOf("unity/" + file);
        JsonNode actual = entry["meta"] is not null
            ? UnityJson.Node(UnityFile.ReadMeta(File.ReadAllBytes(path)))
            : UnityJson.Documents(UnityFile.Read(path));
        Assert.Equal((entry["meta"] ?? entry["documents"])!.ToJsonString(), actual.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(Materials))]
    public void A_material_reads_as_the_outline_worked_out_by_hand(string file)
    {
        JsonNode expected = Case("materials", "file", file)["material"]!;
        JsonNode actual = UnityJson.Material(UnityMaterial.ReadFile(FixtureFiles.PathOf("unity/" + file)));
        Assert.True(JsonNode.DeepEquals(expected, actual), actual.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(MalformedMaterials))]
    public void A_malformed_material_is_refused(string file) =>
        Assert.Throws<InvalidDataException>(() => UnityMaterial.ReadFile(FixtureFiles.PathOf("unity/" + file)));

    [Theory]
    [MemberData(nameof(Meshes))]
    public void A_mesh_reads_as_the_outline_worked_out_by_hand(string file)
    {
        JsonNode expected = Case("meshes", "file", file)["mesh"]!;
        JsonNode actual = UnityJson.Mesh(UnityMesh.ReadFile(FixtureFiles.PathOf("unity/" + file)));
        Assert.True(JsonNode.DeepEquals(expected, actual), actual.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(UnityMadeMeshes))]
    public void A_mesh_written_by_unity_reads_as_unity_reported_its_first_texture_coordinate_set(string file)
    {
        JsonNode expected = Case("unity_made_meshes", "file", file);
        UnityMeshChannel channel = UnityMesh.ReadFile(FixtureFiles.PathOf("unity/" + file)).Channels.Single(candidate => candidate.Name == "uv0");
        Assert.Equal(expected["format"]!.GetValue<int>(), channel.Format);
        Assert.Equal(expected["dimension"]!.GetValue<int>(), channel.Dimension);
        Assert.Equal(expected["values"]!.AsArray().Select(value => value!.GetValue<double>()), channel.Values);
    }

    [Theory]
    [MemberData(nameof(UnityMadeCompressedMeshes))]
    public void A_compressed_mesh_written_by_unity_reads_as_unity_decoded_it(string file)
    {
        JsonNode expected = Case("unity_made_compressed_meshes", "file", file);
        UnityMesh mesh = UnityMesh.ReadFile(FixtureFiles.PathOf("unity/" + file));
        Assert.Equal(expected["compression"]!.GetValue<string>(), mesh.Compression);
        JsonObject channels = expected["channels"]!.AsObject();
        Assert.Equal(channels.Select(channel => channel.Key).Order(), mesh.Channels.Select(channel => channel.Name).Order());
        foreach (UnityMeshChannel channel in mesh.Channels)
            Assert.Equal(channels[channel.Name]!.AsArray().Select(value => value!.GetValue<double>()), channel.Values);
        Assert.Equal(expected["indices"]!.AsArray().Select(value => (long)value!.GetValue<int>()), mesh.Indices);
    }

    [Theory]
    [MemberData(nameof(MalformedMeshes))]
    public void A_malformed_mesh_is_refused(string file) =>
        Assert.Throws<InvalidDataException>(() => UnityMesh.ReadFile(FixtureFiles.PathOf("unity/" + file)));

    [Theory]
    [MemberData(nameof(HumanDescriptions))]
    public void A_human_description_reads_as_the_outline_worked_out_by_hand(string file)
    {
        JsonNode expected = Case("human_descriptions", "file", file)["human_description"]!;
        JsonNode actual = UnityJson.HumanDescription(UnityHumanDescription.ReadFile(FixtureFiles.PathOf("unity/" + file)));
        Assert.True(JsonNode.DeepEquals(expected, actual), actual.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(MalformedHumanDescriptions))]
    public void A_malformed_human_description_is_refused(string file) =>
        Assert.Throws<InvalidDataException>(() => UnityHumanDescription.ReadFile(FixtureFiles.PathOf("unity/" + file)));

    [Theory]
    [MemberData(nameof(TextureImporters))]
    public void A_texture_importer_reads_as_the_outline_worked_out_by_hand(string file)
    {
        JsonNode expected = Case("texture_importers", "file", file)["texture_importer"]!;
        JsonNode actual = UnityJson.TextureImporter(UnityTextureImporter.ReadFile(FixtureFiles.PathOf("unity/" + file)));
        Assert.True(JsonNode.DeepEquals(expected, actual), actual.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(MalformedTextureImporters))]
    public void A_malformed_texture_importer_is_refused(string file) =>
        Assert.Throws<InvalidDataException>(() => UnityTextureImporter.ReadFile(FixtureFiles.PathOf("unity/" + file)));

    [Theory]
    [MemberData(nameof(MalformedPackages))]
    public void A_malformed_package_is_refused(string input) =>
        Assert.Throws<InvalidDataException>(() => UnityPackage.Read(FixtureFiles.PathOf("unity/" + input)));

    [Theory]
    [MemberData(nameof(MalformedYaml))]
    public void A_malformed_yaml_file_is_refused(string input) =>
        Assert.Throws<InvalidDataException>(() => UnityFile.Read(FixtureFiles.PathOf("unity/" + input)));

    [Fact]
    public void Keeping_text_serialized_assets_keeps_the_yaml_and_drops_the_image()
    {
        UnityPackage package = UnityPackage.Read(FixtureFiles.PathOf("unity/fixture_project.unitypackage"), UnityPackageAssetBytes.TextSerialized);
        Assert.NotNull(package.EntryAt("Assets/Fixture/Prefabs/Box.prefab")!.Asset);
        UnityPackageEntry image = package.EntryAt("Assets/Fixture/Textures/Checker.png")!;
        Assert.Null(image.Asset);
        Assert.True(image.AssetLength > 0);
        Assert.True(package.EntryAt("Assets/Fixture")!.IsFolder);
    }

    [Fact]
    public void The_assets_kept_are_the_bytes_the_project_holds()
    {
        UnityPackage package = UnityPackage.Read(FixtureFiles.PathOf("unity/fixture_project.unitypackage"));
        foreach (UnityPackageEntry entry in package.Entries.Where(entry => entry.HasAsset))
            Assert.Equal(File.ReadAllBytes(FixtureFiles.PathOf("unity/project/" + entry.Path)), entry.Asset);
    }

    [Fact]
    public void Extracting_lays_the_project_out_and_maps_every_guid()
    {
        string folder = Path.Combine(Path.GetTempPath(), "unity-extract-" + Guid.NewGuid().ToString("N"));
        try
        {
            GuidMap map = UnityPackage.Extract(FixtureFiles.PathOf("unity/fixture_project.unitypackage"), folder);
            UnityPackage package = UnityPackage.Read(FixtureFiles.PathOf("unity/fixture_project.unitypackage"), UnityPackageAssetBytes.None);
            Assert.Equal(package.GuidMap().Paths.OrderBy(pair => pair.Key), map.Paths.OrderBy(pair => pair.Key));
            foreach (UnityPackageEntry entry in package.Entries.Where(entry => entry.HasAsset))
            {
                Assert.Equal(File.ReadAllBytes(FixtureFiles.PathOf("unity/project/" + entry.Path)), File.ReadAllBytes(Path.Combine(folder, entry.Path)));
                Assert.True(File.Exists(Path.Combine(folder, entry.Path + ".meta")));
            }
            Assert.Empty(Directory.GetDirectories(folder, ".unitypackage-staging-*"));
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_project_folder_maps_the_same_guids_as_its_package()
    {
        GuidMap fromProject = GuidMap.FromProject(FixtureFiles.PathOf("unity/project"));
        GuidMap fromPackage = UnityPackage.Read(FixtureFiles.PathOf("unity/fixture_project.unitypackage"), UnityPackageAssetBytes.None).GuidMap();
        Assert.Equal(fromPackage.Paths.OrderBy(pair => pair.Key), fromProject.Paths.OrderBy(pair => pair.Key));
        Assert.Empty(fromProject.Duplicates);
    }

    [Theory]
    [InlineData("{fileID: 0}", 0L, null, null)]
    [InlineData("{fileID: -4400000000000000001}", -4400000000000000001L, null, null)]
    [InlineData("{fileID: 2100000, guid: 0f000000000000000000000000000006, type: 2}", 2100000L, "0f000000000000000000000000000006", 2)]
    public void A_reference_reads_its_file_id_guid_and_type(string flow, long fileId, string? guid, int? type)
    {
        UnityReference reference = UnityReference.From(UnityYaml.Parse("value: " + flow)["value"])!;
        Assert.Equal(new UnityReference(fileId, guid, type), reference);
    }

    public static TheoryData<string> Scenes() => [.. Manifest()["scenes"]!.AsArray().Select(entry => entry!["asset"]!.GetValue<string>())];

    [Theory]
    [MemberData(nameof(Scenes))]
    public void A_scene_graph_matches_the_outline_worked_out_by_hand(string asset)
    {
        JsonNode expected = Case("scenes", "asset", asset);
        UnityProject project = UnityProject.FromPackages(UnityPackage.Read(FixtureFiles.PathOf("unity/" + expected["package"]!.GetValue<string>()), UnityPackageAssetBytes.TextSerialized));
        UnitySceneGraph graph = UnitySceneGraph.ResolvePath(project, asset);
        Assert.Equal(expected["roots"]!.ToJsonString(), new JsonArray([.. graph.Roots.Select(root => (JsonNode)graph.Objects[root].Name)]).ToJsonString());
        Assert.Equal(expected["objects"]!.ToJsonString(), SceneObjects(graph).ToJsonString());

        Dictionary<long, string> pathOfTransform = graph.Objects.Values.Where(item => item.Transform is not null)
            .ToDictionary(item => item.Transform!.Address, item => PathOf(graph, item.Address));
        UnitySceneComponent? spinner = graph.Objects.Values.SelectMany(item => item.Components).FirstOrDefault(component => component.TypeName == "MonoBehaviour");
        string? spinnerTarget = spinner is null ? null : pathOfTransform[UnityReference.From(spinner.Fields["target"])!.FileId];
        Assert.Equal(expected["spinner_target"]?.GetValue<string>(), spinnerTarget);

        JsonArray models = [.. graph.ModelInstances.Select(model => (JsonNode)new JsonObject
        {
            ["model"] = model.ModelPath,
            ["parent"] = model.Parent is long parent ? pathOfTransform[parent] : null,
            ["overrides"] = model.Overrides.Count,
        })];
        Assert.Equal(expected["model_instances"]!.ToJsonString(), models.ToJsonString());
        JsonArray attached = [.. graph.Objects.Values.Where(item => item.ParentInModel is not null).Select(item => (JsonNode)new JsonObject
        {
            ["path"] = item.Name,
            ["model"] = project.PathOf(item.ParentInModel!.ModelGuid),
            ["file_id"] = item.ParentInModel.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        })];
        Assert.Equal(expected["attached_to_models"]!.ToJsonString(), attached.ToJsonString());
        JsonArray stale = [.. graph.StaleOverrides.Select(entry => (JsonNode)new JsonObject
        {
            ["property"] = entry.Override.PropertyPath,
            ["target_file_id"] = entry.Override.Target.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["reason"] = entry.Reason,
        })];
        Assert.Equal(expected["stale_overrides"]!.ToJsonString(), stale.ToJsonString());
        Assert.Empty(graph.Unresolved);
    }

    private static string PathOf(UnitySceneGraph graph, long address)
    {
        UnitySceneObject item = graph.Objects[address];
        return item.Parent is long parent ? PathOf(graph, parent) + "/" + item.Name : item.Name;
    }

    private static JsonArray SceneObjects(UnitySceneGraph graph)
    {
        JsonArray objects = [];
        void Visit(long address, string prefix)
        {
            UnitySceneObject item = graph.Objects[address];
            string path = prefix.Length == 0 ? item.Name : prefix + "/" + item.Name;
            UnitySceneComponent? renderer = item.Components.FirstOrDefault(component => component.TypeName == "MeshRenderer");
            objects.Add(new JsonObject
            {
                ["path"] = path,
                ["active"] = item.Active,
                ["components"] = new JsonArray([.. item.Components.Select(component => (JsonNode)component.TypeName)]),
                ["position"] = UnityJson.Node(item.Transform!.Fields["m_LocalPosition"]!),
                ["materials"] = new JsonArray([.. (renderer?.Fields["m_Materials"] as UnityYamlSequence)?.Items
                    .Select(material => (JsonNode)UnityReference.From(material)!.Guid!) ?? []]),
            });
            foreach (long child in item.Children)
                Visit(child, path);
        }
        foreach (long root in graph.Roots)
            Visit(root, "");
        return objects;
    }

    [Fact]
    public void A_repeated_key_keeps_every_value_in_order()
    {
        UnityYamlMapping mapping = (UnityYamlMapping)UnityYaml.Parse("m:\n  data: 1\n  data: 2\n  other: 3")["m"]!;
        Assert.Equal(["1", "2"], mapping.GetAll("data").Select(node => node.Text));
        Assert.Equal("1", mapping.Get("data")!.Text);
        Assert.True(mapping.HasRepeatedKeys);
    }

    [Fact]
    public void The_deepest_nesting_the_reader_takes_reads_to_its_innermost_value()
    {
        JsonNode deepest = Manifest()["deepest"]!;
        UnityDocument document = UnityFile.Read(FixtureFiles.PathOf("unity/" + deepest["file"]!.GetValue<string>())).Documents.Single();
        UnityYamlNode? node = document.Fields;
        for (int level = 0; level < deepest["levels"]!.GetValue<int>(); level++)
            node = node!["a"];
        Assert.Equal("1", node!.Text);
    }

    [Theory]
    [InlineData("a: 1\n  b: 2")]
    [InlineData("a: - b")]
    [InlineData("a: b: c")]
    [InlineData("a: [1, 2")]
    [InlineData("a: \"\\q\"")]
    [InlineData("- a\nb: 1")]
    public void Yaml_outside_what_unity_writes_is_refused(string text) =>
        Assert.Throws<InvalidDataException>(() => UnityYaml.Parse(text));
}
