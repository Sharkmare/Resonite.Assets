#if ENGINE
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Assimp;
using Elements.Assets;
using Elements.Core;
using Resonite.Assets.Gltf;
using Resonite.Assets.Meshes;
using EngineBone = Elements.Assets.Bone;
using EngineMeshX = Elements.Assets.MeshX;
using Resonite.Assets.Values;
using Mesh = Resonite.Assets.Meshes.Mesh;
using Submesh = Resonite.Assets.Meshes.Submesh;
using BlendShapeFrame = Resonite.Assets.Meshes.BlendShapeFrame;

namespace Resonite.Assets.EngineTests;

// Imports each glTF fixture the way FrooxEngine.ModelImporter does: the native Assimp the engine ships, the importer's
// post-processing flags, the engine's own PreprocessScene (called by reflection), then ImportMesh's loops on the engine's
// MeshX. The result is compared with what GltfToMesh writes, corner by corner, so Assimp's vertex welding and triangle
// reordering do not matter. Where the converter keeps data the importer rounds or loses, the comparison says so by name.
//
// What the engine's Assimp does differently, measured here:
// - a three-component COLOR_0 gets alpha 0, where glTF says 1; the converter writes 1.
// - TANGENT morph targets are ignored, the morphed tangent is the base one; the converter keeps them.
// - a skin without inverseBindMatrices crashes the import; that case is not run here.
// - normalized integer TEXCOORD values are read as if they were floats; those UVs are left out of the comparison.
// - LimitBoneWeights removes a joint whose every weight it trimmed; the converter keeps every joint of the skin.
public class GltfEngineTests
{
    internal const PostProcessSteps ImporterFlags = PostProcessSteps.JoinIdenticalVertices | PostProcessSteps.ImproveCacheLocality
        | PostProcessSteps.PopulateArmatureData | PostProcessSteps.GenerateUVCoords | PostProcessSteps.FindInstances
        | PostProcessSteps.FlipWindingOrder | PostProcessSteps.LimitBoneWeights;

    internal static readonly MethodInfo PreprocessScene = EngineLibraries.FrooxEngine.GetType("FrooxEngine.ModelImporter")!
        .GetMethod("PreprocessScene", BindingFlags.NonPublic | BindingFlags.Static)!;

    // A native access violation takes the test host down with it.
    private static readonly HashSet<string> CrashesTheEngine = ["skin_without_inverse_bind_matrices.glb"];

    private static readonly HashSet<string> MisreadTexcoords = ["normalized_texcoords.glb"];

    public static TheoryData<string> Cases()
    {
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(Fixtures.PathOf("gltf/cases.json")));
        return [.. manifest.RootElement.GetProperty("cases").EnumerateArray()
            .Select(entry => entry.GetProperty("input").GetString()!)
            .Where(input => !CrashesTheEngine.Contains(input))];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Converter_matches_the_engine_import(string input)
    {
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllBytes(Fixtures.PathOf("gltf/cases.json")));
        JsonElement entry = manifest.RootElement.GetProperty("cases").EnumerateArray().Single(candidate => candidate.GetProperty("input").GetString() == input);
        string? meshName = entry.GetProperty("mesh").GetString();
        string path = Fixtures.PathOf($"gltf/{input}");
        Mesh converted = MeshXFormat.Read(Fixtures.PathOf($"gltf/{entry.GetProperty("output").GetString()}"));

        Mesh engine = EngineImport(path, meshName ?? SingleMeshName(path));

        AssertSameCorners(converted, engine, ThreeComponentColours(path), compareTexcoords: !MisreadTexcoords.Contains(input));
        foreach (Meshes.Bone engineBone in engine.Bones)
        {
            Meshes.Bone convertedBone = converted.Bones.Single(bone => bone.Name == engineBone.Name);
            AssertClose(Elements(convertedBone.BindPose), Elements(engineBone.BindPose), 1e-5f, $"bind pose of {engineBone.Name}");
        }
        HashSet<int> weighted = [.. converted.BoneBindings?.SelectMany(Influences) ?? []];
        Assert.All(Enumerable.Range(0, converted.Bones.Count).Where(bone => !engine.Bones.Any(engineBone => engineBone.Name == converted.Bones[bone].Name)),
            bone => Assert.DoesNotContain(bone, weighted));
        Assert.Equal(converted.BlendShapes.Select(shape => shape.Name), engine.BlendShapes.Select(shape => shape.Name));
    }

    private static IEnumerable<int> Influences(Meshes.BoneBinding binding) =>
        new[] { (binding.BoneIndex0, binding.Weight0), (binding.BoneIndex1, binding.Weight1), (binding.BoneIndex2, binding.Weight2), (binding.BoneIndex3, binding.Weight3) }
            .Where(influence => influence.Item1 >= 0 && influence.Item2 > 0f).Select(influence => influence.Item1);

    private static bool ThreeComponentColours(string path)
    {
        using GltfFile file = GltfFile.Read(path);
        return Enumerable.Range(0, file.Count("meshes"))
            .SelectMany(mesh => file.Item("meshes", mesh).GetProperty("primitives").EnumerateArray())
            .Any(primitive => primitive.GetProperty("attributes").TryGetProperty("COLOR_0", out JsonElement color) && file.AccessorComponents(color.GetInt32()) == 3);
    }

    private static string SingleMeshName(string path)
    {
        using GltfFile file = GltfFile.Read(path);
        return file.Item("meshes", 0).TryGetProperty("name", out JsonElement name) ? name.GetString()! : "";
    }

    private static Mesh EngineImport(string path, string meshName) =>
        EngineImport(path, scene => FindHolder(scene.RootNode, scene, meshName) ?? throw new InvalidOperationException($"No node holds mesh '{meshName}'."));

    internal static Mesh EngineImport(string path, Func<Scene, Node> findHolder)
    {
        using var context = new AssimpContext { Scale = 1f };
        context.SetConfig(new Assimp.Configs.NormalSmoothingAngleConfig(66f));
        context.SetConfig(new Assimp.Configs.TangentSmoothingAngleConfig(10f));
        Scene scene = context.ImportFile(path, ImporterFlags);
        PreprocessScene.Invoke(null, [scene]);
        Node holder = findHolder(scene);
        EngineMeshX meshx = ImportMesh(holder.MeshIndices, scene);
        string file = Path.Combine(Path.GetTempPath(), $"resonite-assets-{Guid.NewGuid():N}.meshx");
        try
        {
            meshx.SaveToFile(file);
            return MeshXFormat.Read(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    // Assimp names a glTF primitive's mesh after the glTF mesh, with "-N" added when the mesh has several primitives.
    private static Node? FindHolder(Node node, Scene scene, string meshName)
    {
        if (node.MeshCount > 0 && node.MeshIndices.All(index => scene.Meshes[index].Name == meshName || scene.Meshes[index].Name.StartsWith(meshName + "-", StringComparison.Ordinal)))
            return node;
        return node.Children.Select(child => FindHolder(child, scene, meshName)).FirstOrDefault(found => found is not null);
    }

    // ModelImporter.ImportMesh, with ImportBones and ImportVertexColors on, every optional mesh step off and the default winding.
    internal static EngineMeshX ImportMesh(List<int> indices, Scene scene)
    {
        Assimp.Mesh[] meshes = [.. indices.Select(index => scene.Meshes[index])];
        int vertexCount = 0;
        bool importNormals = false, importTangents = false, importColors = false, importBones = false, importBlendshapes = false;
        int[]? uvChannelDimension = null;
        foreach (Assimp.Mesh mesh in meshes)
        {
            importNormals |= mesh.HasNormals;
            importTangents |= mesh.HasTangentBasis;
            importColors |= mesh.HasVertexColors(0);
            importBones |= mesh.HasBones;
            importBlendshapes |= mesh.HasMeshAnimationAttachments;
            uvChannelDimension = uvChannelDimension.EnsureSize(mesh.TextureCoordinateChannelCount, keepData: true);
            for (int channel = 0; channel < mesh.TextureCoordinateChannelCount; channel++)
                uvChannelDimension[channel] = MathX.Max(uvChannelDimension[channel], mesh.UVComponentCount[channel]);
            vertexCount += mesh.VertexCount;
        }
        var meshx = new EngineMeshX();
        meshx.IncreaseVertexCount(vertexCount);
        meshx.HasNormals = importNormals;
        meshx.HasTangents = importTangents;
        meshx.HasColors = importColors;
        meshx.HasBoneBindings = importBones;
        for (int channel = 0; channel < (uvChannelDimension?.Length ?? 0); channel++)
            meshx.SetUV_Dimension(channel, uvChannelDimension![channel]);

        int vertexIndex = 0;
        foreach (Assimp.Mesh mesh in meshes)
        {
            for (int m = 0; m < mesh.VertexCount; m++)
            {
                Vertex v = meshx.GetVertex(vertexIndex++);
                v.PositionUnsafe = Engine(mesh.Vertices[m]);
                if (importNormals && mesh.HasNormals)
                {
                    v.NormalUnsafe = Engine(mesh.Normals[m]);
                    if (importTangents && mesh.HasTangentBasis)
                    {
                        float3 tangent = Engine(mesh.Tangents[m]);
                        float3 bitangent = Engine(mesh.BiTangents[m]);
                        v.Tangent4Unsafe = new float4(in tangent, (MathX.Dot(MathX.Cross(in v.NormalUnsafe, in tangent), in bitangent) <= 0f) ? 1 : (-1));
                    }
                }
                for (int uv = 0; uv < mesh.TextureCoordinateChannelCount; uv++)
                {
                    float3 uvValue = Engine(mesh.TextureCoordinateChannels[uv][m]);
                    switch (meshx.GetUV_Dimension(uv))
                    {
                        case 2: meshx.GetRawUVs(uv)[v.IndexUnsafe] = uvValue.xy; break;
                        case 3: meshx.GetRawUVs_3D(uv)[v.IndexUnsafe] = uvValue; break;
                        default: throw new InvalidOperationException("Unexpected UV dimension");
                    }
                }
                if (importColors && mesh.HasVertexColors(0))
                {
                    Color4D color = mesh.VertexColorChannels[0][m];
                    v.ColorUnsafe = new colorX(color.R, color.G, color.B, color.A).LinearColor;
                }
            }
        }

        vertexIndex = 0;
        foreach (Assimp.Mesh mesh in meshes)
        {
            PointSubmesh? points = null;
            TriangleSubmesh? triangles = null;
            foreach (Face face in mesh.Faces)
            {
                if (face.IndexCount == 1)
                {
                    // ImportMesh adds a point without the mesh's vertex offset, so every point primitive after the first
                    // mesh lands on the wrong vertices in the engine; the offset is added here so the comparison measures
                    // the converter, which places points correctly.
                    points ??= meshx.AddSubmesh<PointSubmesh>();
                    points.AddPoint(vertexIndex + face.Indices[0]);
                }
                else if (face.IndexCount == 3)
                {
                    triangles ??= meshx.AddSubmesh<TriangleSubmesh>();
                    triangles.AddTriangle(vertexIndex + face.Indices[0], vertexIndex + face.Indices[1], vertexIndex + face.Indices[2]);
                }
                else if (face.IndexCount == 4)
                {
                    triangles ??= meshx.AddSubmesh<TriangleSubmesh>();
                    triangles.AddQuadAsTriangles(vertexIndex + face.Indices[0], vertexIndex + face.Indices[1], vertexIndex + face.Indices[2], vertexIndex + face.Indices[3]);
                }
                else if (face.IndexCount > 4)
                {
                    triangles ??= meshx.AddSubmesh<TriangleSubmesh>();
                    int offset = vertexIndex;
                    triangles.AddTriangleFan(face.IndexCount, corner => offset + face.Indices[corner]);
                }
            }
            vertexIndex += mesh.VertexCount;
        }

        if (importBlendshapes)
        {
            for (int shapeIndex = 0; shapeIndex < meshes[0].MeshAnimationAttachmentCount; shapeIndex++)
            {
                MeshAnimationAttachment baseAnimMesh = meshes[0].MeshAnimationAttachments[shapeIndex];
                string name = baseAnimMesh.Name;
                while (meshx.HasBlendShape(name))
                    name += "_";
                DenseBlendShape blendshape = meshx.AddDenseBlendShape(name);
                DenseBlendShapeFrame frame = blendshape.AddFrame(1f);
                blendshape.HasNormals = baseAnimMesh.HasNormals;
                blendshape.HasTangents = baseAnimMesh.HasTangentBasis;
                int index = 0;
                foreach (Assimp.Mesh mesh in meshes)
                {
                    MeshAnimationAttachment animMesh = mesh.MeshAnimationAttachments[shapeIndex];
                    for (int vertex = 0; vertex < animMesh.VertexCount; vertex++)
                    {
                        frame.RawPositions[index] = Engine(animMesh.Vertices[vertex]) - meshx.RawPositions[index];
                        if (blendshape.HasNormals)
                            frame.RawNormals[index] = Engine(animMesh.Normals[vertex]).Normalized - meshx.RawNormals[index].Normalized;
                        if (blendshape.HasTangents)
                            frame.RawTangents[index] = Engine(animMesh.Tangents[vertex]).Normalized - meshx.RawTangents[index].xyz.Normalized;
                        index++;
                    }
                }
            }
        }

        if (importBones)
        {
            var importedBones = new Dictionary<string, EngineBone>();
            vertexIndex = 0;
            foreach (Assimp.Mesh mesh in meshes)
            {
                if (mesh.HasBones)
                {
                    foreach (Assimp.Bone assimpBone in mesh.Bones)
                    {
                        if (!importedBones.TryGetValue(assimpBone.Name, out EngineBone? bone))
                        {
                            bone = meshx.AddBone(assimpBone.Name);
                            Matrix4x4 m = assimpBone.OffsetMatrix;
                            bone.BindPose = new float4x4(m.A1, m.A2, m.A3, m.A4, m.B1, m.B2, m.B3, m.B4, m.C1, m.C2, m.C3, m.C4, m.D1, m.D2, m.D3, m.D4);
                            importedBones.Add(assimpBone.Name, bone);
                        }
                        foreach (VertexWeight weight in assimpBone.VertexWeights)
                        {
                            Vertex vert = meshx.GetVertex(weight.VertexID + vertexIndex);
                            Elements.Assets.BoneBinding binding = vert.BoneBinding;
                            binding.AddBone(bone, weight.Weight);
                            vert.BoneBinding = binding;
                        }
                    }
                }
                vertexIndex += mesh.VertexCount;
            }
            meshx.SortTrimAndNormalizeBoneWeights();
            meshx.FillInEmptyBindings(0);
        }
        return meshx;
    }

    private static float3 Engine(Vector3D vector) => new(vector.X, vector.Y, vector.Z);

    // A corner is the exact text of its vertex's attributes; triangles compare as rotation-free multisets per submesh.
    internal static void AssertSameCorners(Mesh converted, Mesh engine, bool engineAlphaIsZero, bool compareTexcoords)
    {
        Assert.Equal(converted.Submeshes.Count, engine.Submeshes.Count);
        string[] convertedKeys = [.. Enumerable.Range(0, converted.VertexCount).Select(vertex => VertexKey(converted, vertex, linearizeColours: true, normalizeWeights: true, zeroAlpha: engineAlphaIsZero, compareTexcoords))];
        string[] engineKeys = [.. Enumerable.Range(0, engine.VertexCount).Select(vertex => VertexKey(engine, vertex, linearizeColours: false, normalizeWeights: false, zeroAlpha: false, compareTexcoords))];
        for (int submesh = 0; submesh < converted.Submeshes.Count; submesh++)
        {
            Submesh ours = converted.Submeshes[submesh]!;
            Submesh theirs = engine.Submeshes[submesh]!;
            Assert.Equal(ours.Topology, theirs.Topology);
            List<string> expected = Elementwise(ours, convertedKeys);
            List<string> actual = Elementwise(theirs, engineKeys);
            string[] missing = [.. expected.Except(actual)];
            string[] extra = [.. actual.Except(expected)];
            Assert.True(expected.SequenceEqual(actual), $"Submesh {submesh}: {expected.Count} converted elements, {actual.Count} imported.\nOnly converted:\n{string.Join("\n", missing.Take(4))}\nOnly imported:\n{string.Join("\n", extra.Take(4))}");
        }

        var engineByKey = new Dictionary<string, int>();
        for (int vertex = 0; vertex < engine.VertexCount; vertex++)
            engineByKey.TryAdd(engineKeys[vertex], vertex);
        for (int vertex = 0; vertex < converted.VertexCount; vertex++)
        {
            if (!engineByKey.TryGetValue(convertedKeys[vertex], out int engineVertex))
                continue;
            for (int shape = 0; shape < converted.BlendShapes.Count; shape++)
                AssertSameFullWeightShape(converted, vertex, engine, engineVertex, shape);
        }
    }

    // The importer stores (base + delta) - base and differences of normalized vectors; the converter keeps the file's deltas.
    // Both reach the same vertex at full weight, which is what is compared.
    private static void AssertSameFullWeightShape(Mesh converted, int vertex, Mesh engine, int engineVertex, int shape)
    {
        BlendShapeFrame ours = converted.BlendShapes[shape].Frames.Single();
        BlendShapeFrame theirs = engine.BlendShapes[shape].Frames.Single();
        string where = $"blendshape {converted.BlendShapes[shape].Name}, vertex {vertex}";
        AssertClose(Add(converted.Positions[vertex], ours.DensePositions(converted.VertexCount)[vertex]), Add(engine.Positions[engineVertex], theirs.DensePositions(engine.VertexCount)[engineVertex]), 1e-6f, where);
        if (theirs.NormalDeltas is not null && converted.Normals is not null)
            AssertClose(Normalized(Add(converted.Normals[vertex], ours.DenseNormals(converted.VertexCount)?[vertex] ?? default)),
                Normalized(Add(Normalized(engine.Normals![engineVertex]), theirs.DenseNormals(engine.VertexCount)![engineVertex])), 1e-5f, where + " normal");
        if (theirs.TangentDeltas is not null)
            Assert.Equal(default, theirs.DenseTangents(engine.VertexCount)![engineVertex]);
    }

    private static List<string> Elementwise(Submesh submesh, string[] keys)
    {
        var elements = new List<string>();
        for (int start = 0; start < submesh.Indices.Length; start += submesh.IndicesPerElement)
        {
            string[] corners = [.. submesh.Indices.Skip(start).Take(submesh.IndicesPerElement).Select(index => keys[index])];
            int first = Enumerable.Range(0, corners.Length).MinBy(corner => corners[corner], StringComparer.Ordinal);
            elements.Add(string.Join(" | ", Enumerable.Range(0, corners.Length).Select(offset => corners[(first + offset) % corners.Length])));
        }
        elements.Sort(StringComparer.Ordinal);
        return elements;
    }

    // Converter colours are the file's values and its weights stay unscaled; they are put through the import's own conversions first.
    private static string VertexKey(Mesh mesh, int vertex, bool linearizeColours, bool normalizeWeights, bool zeroAlpha, bool compareTexcoords)
    {
        var parts = new List<string> { $"p{Bits(mesh.Positions[vertex].X)},{Bits(mesh.Positions[vertex].Y)},{Bits(mesh.Positions[vertex].Z)}" };
        if (mesh.Normals is Float3[] normals)
            parts.Add($"n{Bits(normals[vertex].X)},{Bits(normals[vertex].Y)},{Bits(normals[vertex].Z)}");
        if (mesh.Tangents is Float4[] tangents)
            parts.Add($"t{Bits(tangents[vertex].X)},{Bits(tangents[vertex].Y)},{Bits(tangents[vertex].Z)},{Bits(tangents[vertex].W)}");
        if (mesh.Colors is Values.Color[] colors)
        {
            Values.Color color = colors[vertex];
            color linear = linearizeColours ? new colorX(color.R, color.G, color.B, color.A).LinearColor : new color(color.R, color.G, color.B, color.A);
            parts.Add($"c{Bits(linear.r)},{Bits(linear.g)},{Bits(linear.b)},{Bits(zeroAlpha ? 0f : linear.a)}");
        }
        for (int channel = 0; compareTexcoords && channel < mesh.UvChannels.Count; channel++)
        {
            UvChannel uv = mesh.UvChannels[channel];
            parts.Add($"uv{channel}:" + string.Join(",", uv.Values.Skip(vertex * uv.Dimension).Take(uv.Dimension).Select(Bits)));
        }
        if (mesh.BoneBindings is Meshes.BoneBinding[] bindings)
        {
            Meshes.BoneBinding binding = normalizeWeights ? bindings[vertex].Normalized() : bindings[vertex];
            parts.Add($"b{Bone(mesh, binding.BoneIndex0)}:{Bits(binding.Weight0)},{Bone(mesh, binding.BoneIndex1)}:{Bits(binding.Weight1)},{Bone(mesh, binding.BoneIndex2)}:{Bits(binding.Weight2)},{Bone(mesh, binding.BoneIndex3)}:{Bits(binding.Weight3)}");
        }
        return string.Join(" ", parts);
    }

    private static string Bone(Mesh mesh, int index) => index < 0 ? "-" : mesh.Bones[index].Name;

    private static string Bits(float value) => value == 0f ? "0" : value.ToString("R", CultureInfo.InvariantCulture);

    private static Float3 Add(Float3 a, Float3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    private static Float3 Normalized(Float3 value)
    {
        float length = MathF.Sqrt(value.X * value.X + value.Y * value.Y + value.Z * value.Z);
        return length == 0f ? value : new Float3(value.X / length, value.Y / length, value.Z / length);
    }

    internal static float[] Elements(Values.Float4x4 m) => [m.M00, m.M01, m.M02, m.M03, m.M10, m.M11, m.M12, m.M13, m.M20, m.M21, m.M22, m.M23, m.M30, m.M31, m.M32, m.M33];

    private static void AssertClose(Float3 expected, Float3 actual, float tolerance, string where) =>
        AssertClose([expected.X, expected.Y, expected.Z], [actual.X, actual.Y, actual.Z], tolerance, where);

    internal static void AssertClose(float[] expected, float[] actual, float tolerance, string where)
    {
        for (int index = 0; index < expected.Length; index++)
            Assert.True(Math.Abs(expected[index] - actual[index]) <= tolerance, $"{where}: element {index} is {actual[index]}, expected {expected[index]}.");
    }
}
#endif
