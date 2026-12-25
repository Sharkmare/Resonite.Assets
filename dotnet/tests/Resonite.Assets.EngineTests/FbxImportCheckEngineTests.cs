#if ENGINE
using Assimp;
using Resonite.Assets.Animations;
using Resonite.Assets.Compression;
using Resonite.Assets.Fbx;
using Resonite.Assets.ImportChecks;
using EngineMeshX = Elements.Assets.MeshX;

namespace Resonite.Assets.EngineTests;

/// <summary>Each FBX finding's count against what Assimp, PreprocessScene and ImportMesh do to the file.</summary>
public class FbxImportCheckEngineTests
{
    private static string PathOf(string name) => Fixtures.PathOf($"fbx/{name}.fbx");

    private static Scene Import(string name)
    {
        using var context = new AssimpContext { Scale = 1f };
        Scene scene = context.ImportFile(PathOf(name), GltfEngineTests.ImporterFlags);
        GltfEngineTests.PreprocessScene.Invoke(null, [scene]);
        return scene;
    }

    private static IEnumerable<Node> Nodes(Node node) => node.Children.SelectMany(Nodes).Prepend(node);

    private static EngineMeshX EngineMesh(Scene scene) => GltfEngineTests.ImportMesh([.. Enumerable.Range(0, scene.MeshCount)], scene);

    private static string[] ShapeNames(EngineMeshX meshx) => [.. meshx.BlendShapes.Select(shape => shape.Name)];

    private static ImportFinding? Finding(string name, string id) => FbxImportCheck.Check(PathOf(name)).Findings.SingleOrDefault(finding => finding.Id == id);

    [Theory]
    [InlineData("blender_shape_keys")]
    [InlineData("synthetic_mesh")]
    [InlineData("synthetic_blendshape_findings")]
    public void Every_renamed_channel_arrives_as_channel_dot_shape(string name)
    {
        string[] imported = ShapeNames(EngineMesh(Import(name)));
        ImportFinding finding = Finding(name, FbxImportCheck.BlendshapeRenamed)!;

        string[] channels = [.. finding.Names.Select(label => label[(label.IndexOf('/') + 1)..])];
        Assert.DoesNotContain(imported, channels.Contains);
        Assert.All(channels, channel => Assert.Contains(imported, shape => shape.StartsWith(channel + ".", StringComparison.Ordinal)));
        Assert.Equal(imported.Length, finding.Count);
    }

    [Fact]
    public void An_unnamed_channel_or_shape_arrives_under_the_name_the_check_gives()
    {
        const string Name = "synthetic_unnamed_blendshape";
        string[] imported = ShapeNames(EngineMesh(Import(Name)));
        ImportFinding finding = Finding(Name, FbxImportCheck.UnnamedBlendshape)!;
        string[] converted = [.. FbxToMesh.Convert(PathOf(Name), new FbxMeshOptions { BlendShapeLayout = FbxBlendShapeLayout.PerShapeAsImported }).Mesh.BlendShapes.Select(shape => shape.Name)];

        Assert.Equal(["SubDeformer::.Geometry::", "SubDeformer::.Smile", "Frown.Geometry::", "Smile.Smile"], imported);
        Assert.Equal(imported, converted);
        Assert.Equal(imported.Where(shape => shape.Contains("::")).Select(shape => $"Face/{shape}"), finding.Names);
    }

    [Fact]
    public void The_converted_mesh_of_an_unnamed_channel_has_no_class_prefix()
    {
        var converted = new EngineMeshX(Fixtures.PathOf("fbx/synthetic_unnamed_blendshape.converted.plain.meshx"));

        Assert.DoesNotContain(ShapeNames(converted), shape => shape.Contains("::"));
    }

    [Fact]
    public void The_textures_the_check_names_arrive_in_slots_the_material_mapper_does_not_place()
    {
        const string Name = "synthetic_materials";
        Assimp.Material material = Assert.Single(Import(Name).Materials);
        Dictionary<string, Assimp.TextureType> arrived = material.GetAllMaterialTextures().ToDictionary(slot => Path.GetFileNameWithoutExtension(slot.FilePath).Replace('_', '|'), slot => slot.TextureType);
        string[] ignored = [.. Finding(Name, FbxImportCheck.TextureIgnored)!.Names.Select(item => item["Skin/".Length..])];
        string metallic = Assert.Single(Finding(Name, FbxImportCheck.MetallicTextureIgnored)!.Names)["Skin/".Length..];

        Assert.Equal(["ShininessExponent", "TransparencyFactor", "SpecularColor", "Shininess"], ignored);
        Assert.Equal(Assimp.TextureType.Metalness, arrived[metallic]);
        Assert.Equal(Assimp.TextureType.Shininess, arrived["ShininessExponent"]);
        Assert.Equal(Assimp.TextureType.Opacity, arrived["TransparencyFactor"]);
        Assert.Equal(Assimp.TextureType.Specular, arrived["SpecularColor"]);
        Assert.False(arrived.ContainsKey("Shininess"));
        Assert.Equal(Assimp.TextureType.Diffuse, arrived["DiffuseColor"]);
        Assert.Equal(Assimp.TextureType.Normals, arrived["NormalMap"]);
        Assert.Equal(Assimp.TextureType.Emissive, arrived["EmissiveColor"]);
        Assert.Equal(Assimp.TextureType.BaseColor, arrived["Maya|baseColor"]);
        Assert.Equal(0.5f, material.Opacity);
    }

    [Fact]
    public void The_import_renames_a_duplicate_and_strips_a_shape_that_moves_nothing()
    {
        const string Name = "synthetic_blendshape_findings";
        EngineMeshX meshx = EngineMesh(Import(Name));
        string[] before = ShapeNames(meshx);
        meshx.StripEmptyBlendshapes();
        string[] stripped = [.. before.Except(ShapeNames(meshx))];

        Assert.Equal(["Open.Open", "Smile.Smile", "Smile.Smile_", "Still.Still"], before);
        Assert.Equal(before.Count(shape => shape.EndsWith('_') && before.Contains(shape.TrimEnd('_'))), Finding(Name, GltfImportCheck.DuplicateBlendshapeName)!.Count);
        Assert.Equal(stripped.Select(shape => $"Face/{shape}"), Finding(Name, GltfImportCheck.EmptyBlendshapeStripped)!.Names);
    }

    [Fact]
    public void Assimp_and_the_preprocess_keep_the_mirror_of_each_node_the_check_names()
    {
        const string Name = "synthetic_mirrored_nodes";
        string[] mirrored = [.. Nodes(Import(Name).RootNode).Where(node => node.Transform.Determinant() < 0).Select(node => node.Name)];

        Assert.Equal(["Depth Mirror", "Mirror"], mirrored.Order(StringComparer.Ordinal));
        Assert.Equal(mirrored.Order(StringComparer.Ordinal), Finding(Name, GltfImportCheck.NegativeScaleNode)!.Names.Order(StringComparer.Ordinal));
    }

    // LimitBoneWeights keeps the four heaviest of the five influences and renormalises them.
    [Fact]
    public void The_import_drops_the_lightest_of_five_influences_on_the_vertex_the_check_counts()
    {
        const string Name = "synthetic_five_influences";
        EngineMeshX meshx = EngineMesh(Import(Name));
        Elements.Assets.BoneBinding[] trimmed = [.. Enumerable.Range(0, meshx.VertexCount)
            .Select(vertex => meshx.GetVertex(vertex).BoneBinding)
            .Where(binding => binding.weight3 > 0f)];

        Elements.Assets.BoneBinding binding = Assert.Single(trimmed);
        string[] bones = [.. new[] { binding.boneIndex0, binding.boneIndex1, binding.boneIndex2, binding.boneIndex3 }.Select(index => meshx.GetBone(index).Name)];
        Assert.Equal(["Bone 1", "Bone 2", "Bone 3", "Bone 4"], bones);
        Assert.Equal(1f, binding.weight0 + binding.weight1 + binding.weight2 + binding.weight3, 5);
        Assert.Equal(trimmed.Length, Finding(Name, GltfImportCheck.BoneInfluencesOver4)!.Count);
    }

    // Assimp's animation times are seconds, which the import then reads as milliseconds.
    [Fact]
    public void Assimp_gives_the_animation_times_of_each_stack_in_seconds_as_the_file_holds_them()
    {
        const string Name = "scene_animation";
        Assimp.Animation animation = Import(Name).Animations.Single();
        ImportFinding finding = Finding(Name, FbxImportCheck.AnimationTimeScaled)!;
        double[] keySeconds = [.. animation.NodeAnimationChannels.SelectMany(channel => channel.PositionKeys.Select(key => key.Time / animation.TicksPerSecond))];

        Assert.Equal(2.0, animation.DurationInTicks / animation.TicksPerSecond, 6);
        Assert.Contains(1.5, keySeconds.Select(seconds => Math.Round(seconds, 6)));
        Assert.Equal([animation.Name], finding.Names);
        Assert.Equal(1, finding.Count);
    }

    // The package route writes AnimX in seconds, and the engine's AnimX load runs no importer.
    [Fact]
    public void The_converted_animation_keeps_the_seconds_the_import_reads_as_milliseconds()
    {
        const string Name = "scene_animation";
        FbxAnimationConversion converted = FbxSceneFile.Read(PathOf(Name)).ConvertAnimation(new FbxAnimationOptions { AllowedLosses = FbxSceneFile.AnimationLossNames });
        using var stream = new MemoryStream(AnimXFormat.ToArray(converted.Animation, AssetEncoding.Plain));
        var loaded = new Elements.Assets.AnimX(stream);

        Assert.Equal(2.0f, loaded.GlobalDuration, 5);
        Assert.Equal(2.0f, Enumerable.Range(0, loaded.TrackCount).Max(track => loaded[track].Duration), 5);
    }

    // The package route writes the PerChannel mesh, so drivers keep the channel names Blender wrote.
    [Fact]
    public void The_converted_mesh_keeps_the_channel_names_the_import_renames()
    {
        const string Name = "blender_shape_keys";
        var converted = new EngineMeshX(Fixtures.PathOf($"fbx/{Name}.converted.plain.meshx"));
        ImportFinding finding = Finding(Name, FbxImportCheck.BlendshapeRenamed)!;

        Assert.Equal(finding.Names.Select(label => label[(label.IndexOf('/') + 1)..]), ShapeNames(converted));
        Assert.DoesNotContain(ShapeNames(EngineMesh(Import(Name))), ShapeNames(converted).Contains);
    }
}
#endif
