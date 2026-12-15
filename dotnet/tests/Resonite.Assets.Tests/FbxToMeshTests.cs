using System.Text;
using System.Text.Json.Nodes;
using Resonite.Assets.Compression;
using Resonite.Assets.Conversion;
using Resonite.Assets.Fbx;
using Resonite.Assets.Meshes;
using Resonite.Assets.Tests.Fixtures;

namespace Resonite.Assets.Tests;

// The engine tests compare these conversions with Resonite's own import; these hold the converter to its fixtures and options.
public class FbxToMeshTests
{
    private static JsonNode Manifest() => JsonNode.Parse(File.ReadAllText(FixtureFiles.PathOf("fbx/conversions.json")))!;

    public static TheoryData<string> Inputs() => [.. Manifest()["cases"]!.AsArray().Select(entry => entry!["input"]!.GetValue<string>())];

    private static FbxMeshConversion Converted(string name, FbxMeshOptions? options = null) =>
        FbxToMesh.Convert(FixtureFiles.PathOf($"fbx/{name}.fbx"), options ?? new FbxMeshOptions { AllowedLosses = FbxToMesh.LossNames });

    // One geometry: a triangle, then the given objects and connections after the mesh's own.
    private static FbxDocument Ascii(string polygonIndices, string extraObjects = "", string extraConnections = "") => FbxDocument.Read(Encoding.UTF8.GetBytes($$"""
        Objects:  {
            Geometry: 100, "Geometry::Shape", "Mesh" {
                Vertices: *12 { a: 0,0,0,1,0,0,0,1,0,1,1,0 }
                PolygonVertexIndex: *{{polygonIndices.Split(',').Length}} { a: {{polygonIndices}} }
            }
            Model: 200, "Model::Shape", "Mesh" {
            }
            {{extraObjects}}
        }
        Connections:  {
            C: "OO",200,0
            C: "OO",100,200
            {{extraConnections}}
        }
        """));

    [Theory]
    [MemberData(nameof(Inputs))]
    public void Every_case_converts_to_its_meshx_with_the_listed_losses(string input)
    {
        JsonNode entry = Manifest()["cases"]!.AsArray().Single(candidate => candidate!["input"]!.GetValue<string>() == input)!;
        string[] allowed = [.. entry["allow"]!.AsArray().Select(loss => loss!.GetValue<string>())];
        FbxMeshConversion conversion = FbxToMesh.Convert(FixtureFiles.PathOf($"fbx/{input}"), new FbxMeshOptions { AllowedLosses = allowed });

        Assert.Equal(File.ReadAllBytes(FixtureFiles.PathOf($"fbx/{entry["output"]!.GetValue<string>()}")), MeshXFormat.ToArray(conversion.Mesh, AssetEncoding.Plain));
        Assert.Equal(entry["losses"]!.AsObject().Select(loss => (loss.Key, loss.Value!.GetValue<int>())), conversion.Losses.Select(loss => (loss.Name, loss.Count)));
        Assert.Equal(entry["warnings"]!.GetValue<int>(), conversion.Warnings.Count);
    }

    [Fact]
    public void A_loss_that_was_not_allowed_is_refused()
    {
        var refused = Assert.Throws<LossRefusedException>(() => Converted("synthetic_mesh", new FbxMeshOptions()));
        Assert.Equal([FbxToMesh.ColourSetsBeyondFirst, FbxToMesh.LinePolygons], refused.Losses.Select(loss => loss.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Colours_are_stored_as_srgb_unless_told_otherwise()
    {
        Assert.Equal(ColorProfile.sRGB, Converted("blender_polygons").Mesh.ColorProfile);
        Assert.Equal(ColorProfile.Linear, Converted("blender_polygons", new FbxMeshOptions { VertexColourProfile = ColorProfile.Linear }).Mesh.ColorProfile);
        Assert.Throws<ArgumentException>(() => Converted("blender_polygons", new FbxMeshOptions { VertexColourProfile = ColorProfile.sRGBAlpha }));
    }

    [Fact]
    public void Each_material_is_a_submesh_and_each_polygon_a_fan()
    {
        Mesh mesh = Converted("blender_polygons").Mesh;
        // A quad and a triangle use material 0, the pentagon material 1.
        Assert.Equal([3, 3], mesh.Submeshes.Select(submesh => submesh!.ElementCount));
        Assert.Equal(2, mesh.UvChannels.Count);
    }

    [Fact]
    public void A_cluster_is_a_bone_bound_by_its_transform()
    {
        Mesh mesh = Converted("blender_skinned").Mesh;
        Assert.Equal(["Lower", "Upper"], mesh.Bones.Select(bone => bone.Name));
        Assert.Equal(-1f, mesh.Bones[1].BindPose.M13);
        Assert.All(mesh.BoneBindings!, binding => Assert.Equal(1f, binding.Weight0 + binding.Weight1, 6));
    }

    [Fact]
    public void A_channel_is_one_blendshape_named_as_the_author_named_it()
    {
        Mesh mesh = Converted("blender_shape_keys").Mesh;
        Assert.Equal(["Raise", "Widen"], mesh.BlendShapes.Select(shape => shape.Name));
        Assert.All(mesh.BlendShapes, shape => Assert.Equal(1f, Assert.Single(shape.Frames).Weight));
    }

    [Fact]
    public void The_shapes_of_one_channel_are_its_frames_at_their_full_weights()
    {
        FbxDocument document = Ascii("0,1,-3", """
            Deformer: 300, "Deformer::Shape", "BlendShape" {
            }
            Deformer: 301, "SubDeformer::Smile", "BlendShapeChannel" {
                FullWeights: *2 { a: 40,100 }
            }
            Geometry: 302, "Geometry::Half", "Shape" {
                Indexes: *1 { a: 1 }
                Vertices: *3 { a: 0,0,1 }
            }
            Geometry: 303, "Geometry::Full", "Shape" {
                Indexes: *1 { a: 1 }
                Vertices: *3 { a: 0,0,2 }
            }
            """, """
            C: "OO",300,100
            C: "OO",301,300
            C: "OO",302,301
            C: "OO",303,301
            """);
        BlendShape shape = Assert.Single(FbxToMesh.Convert(document).Mesh.BlendShapes);
        Assert.Equal("Smile", shape.Name);
        Assert.Equal([0.4f, 1f], shape.Frames.Select(frame => frame.Weight));
        Assert.Equal([1f, 2f], shape.Frames.Select(frame => frame.PositionDeltas.Max(delta => delta.Z)));
    }

    [Fact]
    public void Shapes_can_be_split_and_named_as_the_import_names_them()
    {
        Mesh mesh = Converted("synthetic_in_between", new FbxMeshOptions { BlendShapeLayout = FbxBlendShapeLayout.PerShapeAsImported }).Mesh;
        Assert.Equal(["Smile.Half", "Smile.Full"], mesh.BlendShapes.Select(shape => shape.Name));
        Assert.All(mesh.BlendShapes, shape => Assert.Equal(1f, Assert.Single(shape.Frames).Weight));
        Assert.Equal([0.25f, 0.5f], mesh.BlendShapes.Select(shape => shape.Frames[0].PositionDeltas.Max(delta => delta.Y)));
    }

    [Theory]
    [InlineData("0,1,-5")]
    [InlineData("0,1,2")]
    public void A_polygon_outside_the_vertices_or_without_an_end_is_refused(string indices) =>
        Assert.Throws<InvalidDataException>(() => FbxToMesh.Convert(Ascii(indices)));

    [Fact]
    public void A_geometry_without_its_polygons_is_refused() =>
        Assert.Throws<InvalidDataException>(() => FbxToMesh.Convert(FbxDocument.Read(Encoding.UTF8.GetBytes("""
            Objects:  {
                Geometry: 100, "Geometry::Shape", "Mesh" {
                    Vertices: *3 { a: 0,0,0 }
                }
                Model: 200, "Model::Shape", "Mesh" {
                }
            }
            Connections:  {
                C: "OO",200,0
                C: "OO",100,200
            }
            """))));

    [Fact]
    public void A_mesh_is_chosen_by_name()
    {
        Assert.Equal(3, FbxToMesh.Convert(Ascii("0,1,-3"), new FbxMeshOptions { MeshName = "Shape" }).Mesh.VertexCount);
        Assert.Throws<ArgumentException>(() => FbxToMesh.Convert(Ascii("0,1,-3"), new FbxMeshOptions { MeshName = "Other" }));
    }
}
