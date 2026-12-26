using System.Text;
using Resonite.Assets.Animations;
using Resonite.Assets.Conversion;
using Resonite.Assets.Fbx;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Values;

namespace Resonite.Assets.Tests;

// The engine tests compare this read with Assimp's import of the same files.
public class FbxSceneTests
{
    private const double Tolerance = 1e-9;

    private static FbxSceneFile Read(string name) => FbxSceneFile.Read(FixtureFiles.PathOf($"fbx/{name}.fbx"));

    private static FbxAnimationConversion Converted(string name, FbxAnimationOptions? options = null) =>
        Read(name).ConvertAnimation(options ?? new FbxAnimationOptions { AllowedLosses = FbxSceneFile.AnimationLossNames });

    private static FbxSceneFile Ascii(string objects, string connections = "") => FbxSceneFile.Read(FbxDocument.Read(Encoding.UTF8.GetBytes($"Objects:  {{\n{objects}}}\nConnections:  {{\n{connections}}}\n")));

    [Fact]
    public void The_model_tree_keeps_its_parents_and_roots()
    {
        FbxSceneFile file = Read("scene_transforms");

        Assert.Equal(8, file.Models.Count);
        Assert.Equal(7, file.Roots.Count);
        FbxModel child = file.Models.Single(model => model.Name == "Child");
        Assert.Equal("Parent", child.Parent!.Name);
        Assert.Equal([child], child.Parent.Children);
    }

    // The rotation about Y by 90 degrees has the columns (0,0,-1), (0,1,0) and (1,0,0).
    [Fact]
    public void A_local_matrix_is_translation_then_rotation_then_scale()
    {
        FbxModel parent = Read("scene_transforms").Models.Single(model => model.Name == "Parent");
        double[] expected = [0, 0, 2, 3, 0, 2, 0, 0, -2, 0, 0, 0, 0, 0, 0, 1];

        for (int index = 0; index < 16; index++)
            Assert.True(Math.Abs(expected[index] - parent.LocalMatrix[index]) < Tolerance, $"entry {index}: {parent.LocalMatrix[index]}");
        Assert.Equal(new Float3(-3, 0, 0), parent.EngineTransform.Position);
        Assert.Equal(new Float3(2, 2, 2), parent.EngineTransform.Scale);
        Assert.Equal(-Math.Sqrt(0.5), parent.EngineTransform.Rotation.Y, 6);
        Assert.Equal(Math.Sqrt(0.5), parent.EngineTransform.Rotation.W, 6);
    }

    [Fact]
    public void A_pre_rotation_turns_before_the_rotation_and_the_mirror_flips_the_axis()
    {
        FbxModel child = Read("scene_transforms").Models.Single(model => model.Name == "Child");

        Assert.Equal(new Float3(-1, 2, 3), child.EngineTransform.Position);
        Assert.Equal(-Math.Sin(Math.PI / 8), child.EngineTransform.Rotation.Z, 6);
        Assert.Equal(Math.Cos(Math.PI / 8), child.EngineTransform.Rotation.W, 6);
        Assert.False(child.HasShear);
    }

    [Fact]
    public void A_spheric_rotation_order_is_refused_by_name()
    {
        NotSupportedException refused = Assert.Throws<NotSupportedException>(() => Ascii("""
            Model: 1, "Model::Bone", "LimbNode" {
                Properties70:  {
                    P: "RotationOrder", "enum", "", "",6
                }
            }
            """));

        Assert.Contains("Spheric", refused.Message);
    }

    [Fact]
    public void A_skin_names_each_cluster_joint_with_its_vertices_and_bind_matrices()
    {
        FbxSkin skin = Assert.Single(Read("blender_skinned").Skins);

        Assert.Equal("Body", skin.Mesh.Name);
        Assert.Equal(["Lower", "Upper"], skin.Clusters.Select(cluster => cluster.Joint.Name));
        Assert.All(skin.Clusters, cluster => Assert.Equal(cluster.ControlPoints.Length, cluster.Weights.Length));
        Assert.All(skin.Clusters, cluster => Assert.Equal(16, cluster.TransformLink.Length));
        Assert.Contains(skin.BindPoses.Single().Entries, entry => entry.Model.Name == "Lower");
    }

    [Fact]
    public void A_material_keeps_its_properties_and_belongs_to_the_model_that_uses_it()
    {
        FbxSceneFile file = Read("blender_polygons");

        Assert.Equal(["First", "Second"], file.Models.Single().Materials.Select(material => material.Name));
        Assert.All(file.Materials, material => Assert.Equal("Phong", material.ShadingModel));
        Assert.Contains("DiffuseColor", file.Materials[0].Properties.Keys);
    }

    [Fact]
    public void Every_key_of_a_model_is_kept_at_its_time_in_the_mirrored_space()
    {
        FbxAnimationConversion converted = Converted("scene_animation");
        FbxAnimationTarget scale = converted.Targets.Single(target => target.Model.Name == "Hand" && target.Property == FbxAnimationProperty.Scale);

        Assert.Equal("Wave", converted.Animation.Name);
        Assert.Equal(2f, converted.Animation.GlobalDuration);
        CurveTrack<Float3> keys = (CurveTrack<Float3>)converted.Animation.Tracks[scale.TrackIndex];
        Assert.Equal([new Keyframe<Float3>(0f, new Float3(1, 1, 1)), new Keyframe<Float3>(1f, new Float3(1, 2, 1))], keys.Keyframes);
        FbxAnimationTarget position = converted.Targets.Single(target => target.Model.Name == "Bone" && target.Property == FbxAnimationProperty.Translation);
        Assert.Equal(new Float3(-0.5f, 3f, -1f), ((CurveTrack<Float3>)converted.Animation.Tracks[position.TrackIndex]).Keyframes[^1].Value);
    }

    [Fact]
    public void A_motion_the_keys_cannot_repeat_between_them_is_refused_unless_allowed()
    {
        LossRefusedException refused = Assert.Throws<LossRefusedException>(() => Converted("scene_animation", new FbxAnimationOptions()));

        Assert.Contains(refused.Losses, loss => loss.Name == FbxSceneFile.BetweenKeyMotion && loss.Count > 0);
        Assert.Contains(Converted("scene_animation").Losses, loss => loss.Name == FbxSceneFile.BetweenKeyMotion);
    }

    [Fact]
    public void A_cubic_key_is_refused_by_name_and_plays_linear_when_allowed()
    {
        LossRefusedException refused = Assert.Throws<LossRefusedException>(() => Converted("scene_cubic_key", new FbxAnimationOptions()));
        FbxAnimationConversion allowed = Converted("scene_cubic_key");

        Assert.Equal([new ConversionLoss(FbxSceneFile.CubicTangents, 2)], refused.Losses);
        Assert.Equal(KeyframeInterpolation.Linear, ((CurveTrack<Float3>)allowed.Animation.Tracks[0]).SharedInterpolation);
        Assert.NotEmpty(allowed.Warnings);
    }

    [Fact]
    public void A_key_before_time_zero_is_refused_unless_the_shift_is_allowed()
    {
        Assert.Throws<LossRefusedException>(() => Converted("scene_negative_time", new FbxAnimationOptions()));
        CurveTrack<Float3> shifted = (CurveTrack<Float3>)Converted("scene_negative_time").Animation.Tracks[0];

        Assert.Equal([0f, 1.5f], shifted.Keyframes.Select(key => key.Time));
    }

    [Fact]
    public void Several_stacks_need_a_choice()
    {
        FbxSceneFile file = Read("scene_two_stacks");

        Assert.Throws<ArgumentException>(() => file.ConvertAnimation());
        CurveTrack<Float3> second = (CurveTrack<Float3>)file.ConvertAnimation(new FbxAnimationOptions { StackName = "Second" }).Animation.Tracks[0];
        Assert.Equal(new Float3(-2, 0, 0), second.Keyframes[^1].Value);
    }

    [Fact]
    public void An_inherit_type_other_than_the_default_is_refused_by_name()
    {
        NotSupportedException refused = Assert.Throws<NotSupportedException>(() => Ascii("""
            Model: 1, "Model::Bone", "LimbNode" {
                Properties70:  {
                    P: "InheritType", "enum", "", "",0
                }
            }
            """));

        Assert.Contains("fbx-inherit-type", refused.Message);
    }

    [Fact]
    public void A_stack_with_two_layers_is_refused_by_name()
    {
        FbxSceneFile file = Ascii("""
            AnimationStack: 10, "AnimStack::Both", "" {
            }
            AnimationLayer: 11, "AnimLayer::One", "" {
            }
            AnimationLayer: 12, "AnimLayer::Two", "" {
            }
            """, "C: \"OO\", 11, 10\nC: \"OO\", 12, 10\n");

        NotSupportedException refused = Assert.Throws<NotSupportedException>(() => file.ConvertAnimation());

        Assert.Contains("fbx-animation-layers", refused.Message);
    }

    [Fact]
    public void Number_edges_that_no_command_reaches_are_refused()
    {
        string folder = FixtureFiles.PathOf("number_edges/geometry");
        foreach (System.Text.Json.Nodes.JsonNode? entry in System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "library_cases.json")))!["cases"]!.AsArray())
        {
            string path = Path.Combine(folder, entry!["input"]!.GetValue<string>());
            InvalidDataException refusal = Assert.Throws<InvalidDataException>(() => NumberEdge(entry["operation"]!.GetValue<string>(), path));
            foreach (System.Text.Json.Nodes.JsonNode? part in entry["stderr"]!.AsArray())
                Assert.Contains(part!.GetValue<string>(), refusal.Message);
        }
    }

    private static void NumberEdge(string operation, string path)
    {
        if (operation == "gltf-export")
            Gltf.MeshToGltf.Convert(Meshes.MeshXFormat.Read(path), new Gltf.MeshGltfOptions { AllowedLosses = Gltf.MeshToGltf.LossNames });
        else if (operation == "fbx-mesh")
            FbxToMesh.Convert(path, new FbxMeshOptions { AllowedLosses = FbxToMesh.LossNames });
        else
            FbxSceneFile.Read(path).ConvertAnimation(new FbxAnimationOptions { AllowedLosses = FbxSceneFile.AnimationLossNames });
    }
}
