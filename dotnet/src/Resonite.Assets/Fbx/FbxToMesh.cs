using Resonite.Assets.Conversion;
using Resonite.Assets.Gltf;
using Resonite.Assets.Meshes;
using Resonite.Assets.Values;

namespace Resonite.Assets.Fbx;

public sealed class FbxMeshOptions
{
    // The name of the mesh's model node, as the import names its slot. Needed when the file has more than one mesh.
    public string? MeshName { get; init; }
    public IReadOnlyCollection<string> AllowedLosses { get; init; } = [];
    public BoneInfluenceTrim InfluenceTrim { get; init; } = BoneInfluenceTrim.Renormalize;
    // Blender's FBX exporter writes vertex colours as sRGB unless told otherwise, so sRGB keeps what the author painted.
    public ColorProfile VertexColourProfile { get; init; } = ColorProfile.sRGB;
    public FbxBlendShapeLayout BlendShapeLayout { get; init; } = FbxBlendShapeLayout.PerChannel;
}

public enum FbxBlendShapeLayout
{
    // One blendshape per channel, named after it; the channel's in-between shapes are its frames at their full weights.
    PerChannel,
    // One single-frame blendshape per shape, named "channel.shape", as the model import makes them. For matching the
    // drivers of an imported model; the in-between weighting is lost, as it is in the import.
    PerShapeAsImported,
}

public sealed record FbxMeshConversion(Mesh Mesh, IReadOnlyList<ConversionLoss> Losses, IReadOnlyList<string> Warnings);

// Converts one FBX mesh to a MeshX the way Resonite's model import builds it: Assimp's FBX reader
// (code/AssetLib/FBX/FBXMeshGeometry.cpp and FBXConverter.cpp, behaviour measured with the engine's own Assimp),
// the engine's mirror of X, Assimp's FlipWindingOrder and ModelImporter.ImportMesh's fan of every polygon.
// One submesh per material the mesh uses, in ascending material index, as Assimp splits it.
public static class FbxToMesh
{
    public const string BoneInfluencesOver4 = "bone-influences-over-4";
    public const string ColourSetsBeyondFirst = "colour-sets-beyond-first";
    public const string LinePolygons = "line-polygons";

    public static IReadOnlyList<string> LossNames { get; } = [BoneInfluencesOver4, ColourSetsBeyondFirst, LinePolygons];

    public static FbxMeshConversion Convert(string path, FbxMeshOptions? options = null) => Convert(FbxDocument.Read(path), options);

    public static FbxMeshConversion Convert(FbxDocument document, FbxMeshOptions? options = null)
    {
        options ??= new FbxMeshOptions();
        if (options.VertexColourProfile is not (ColorProfile.Linear or ColorProfile.sRGB))
            throw new ArgumentException($"Vertex colours are stored as Linear or sRGB, not {options.VertexColourProfile}.", nameof(options));
        var ledger = new LossLedger(LossNames, options.AllowedLosses);
        var scene = new FbxScene(document);
        FbxNode model = SelectModel(scene, options);
        FbxNode geometry = scene.Children(model).SingleOrDefault(child => child.Name == "Geometry" && FbxScene.Kind(child) == "Mesh")
            ?? throw new InvalidDataException($"Model '{FbxScene.ObjectName(model)}' has no mesh geometry.");
        var warnings = new List<string>();
        Mesh mesh = new MeshBuilder(scene, geometry, ledger, options.InfluenceTrim, options.BlendShapeLayout, warnings).Build();
        if (mesh.Colors is not null)
            mesh.ColorProfile = options.VertexColourProfile;
        mesh.Validate();
        return new FbxMeshConversion(mesh, ledger.RequireAllowed(), warnings);
    }

    private static FbxNode SelectModel(FbxScene scene, FbxMeshOptions options)
    {
        FbxNode[] models = [.. scene.Objects.Where(node => node.Name == "Model" && FbxScene.Kind(node) == "Mesh")];
        if (options.MeshName is string name)
        {
            FbxNode[] matches = [.. models.Where(model => FbxScene.ObjectName(model) == name)];
            return matches.Length == 1 ? matches[0] : throw new ArgumentException($"{matches.Length} meshes are named '{name}'.");
        }
        return models.Length switch
        {
            1 => models[0],
            0 => throw new InvalidDataException("The file has no meshes."),
            _ => throw new ArgumentException($"The file has {models.Length} meshes ({string.Join(", ", models.Select(model => $"'{FbxScene.ObjectName(model)}'"))}); choose one by name."),
        };
    }

    // A polygon corner's values in every layer the import reads; corners of one material that agree on all of them
    // become one vertex, as Assimp's JoinIdenticalVertices leaves them.
    private readonly record struct Corner(int ControlPoint, int Normal, int Tangent, int Binormal, int Colour, string Uvs);

    private sealed class MeshBuilder(FbxScene scene, FbxNode geometry, LossLedger ledger, BoneInfluenceTrim influenceTrim, FbxBlendShapeLayout blendShapeLayout, List<string> warnings)
    {
        private double[] controlPoints = [];
        private readonly List<int[]> polygons = [];
        private readonly List<int[]> polygonCorners = [];
        private LayerData? normals;
        private LayerData? tangents;
        private LayerData? binormals;
        private LayerData? colours;
        private readonly List<LayerData> uvs = [];
        private int[]? materials;

        public Mesh Build()
        {
            // Assimp's MeshGeometry requires both arrays.
            controlPoints = FbxScene.Doubles(geometry.Child("Vertices"), "Vertices") ?? throw new InvalidDataException("The geometry has no Vertices array.");
            if (controlPoints.Length % 3 != 0)
                throw new InvalidDataException($"The geometry has {controlPoints.Length} vertex components, not a multiple of 3.");
            ReadPolygons();
            ReadLayers();

            var positions = new List<Float3>();
            var vertexNormals = new List<Float3>();
            var vertexTangents = new List<Float4>();
            var vertexColours = new List<Color>();
            var vertexUvs = uvs.Select(_ => new List<float>()).ToList();
            var vertexControlPoints = new List<int>();
            var submeshes = new List<Submesh>();
            int[] materialOrder = [.. Enumerable.Range(0, polygons.Count).Select(MaterialOf).Distinct().Order()];
            foreach (int material in materialOrder)
            {
                var vertexOf = new Dictionary<Corner, int>();
                List<int>? points = null, triangles = null;
                foreach (int polygon in Enumerable.Range(0, polygons.Count).Where(polygon => MaterialOf(polygon) == material))
                {
                    int[] corners = [.. Enumerable.Range(0, polygons[polygon].Length).Select(place => VertexOf(polygon, place))];
                    if (corners.Length == 2)
                    {
                        ledger.Add(LinePolygons);
                        continue;
                    }
                    if (corners.Length == 1)
                    {
                        if (points is null)
                        {
                            points = [];
                            submeshes.Add(new Submesh(SubmeshTopology.Points, []));
                        }
                        points.Add(corners[0]);
                        continue;
                    }
                    if (triangles is null)
                    {
                        triangles = [];
                        submeshes.Add(new Submesh(SubmeshTopology.Triangles, []));
                    }
                    // FlipWindingOrder reverses the polygon; ImportMesh then fans it from its first corner.
                    Array.Reverse(corners);
                    for (int fan = 1; fan + 1 < corners.Length; fan++)
                        triangles.AddRange([corners[0], corners[fan], corners[fan + 1]]);
                }
                ReplaceIndices(submeshes, SubmeshTopology.Points, points);
                ReplaceIndices(submeshes, SubmeshTopology.Triangles, triangles);

                int VertexOf(int polygon, int place)
                {
                    int controlPoint = polygons[polygon][place];
                    int corner = polygonCorners[polygon][place];
                    bool hasTangents = normals is not null && tangents is not null && binormals is not null;
                    var key = new Corner(controlPoint, normals?.Index(controlPoint, corner, polygon) ?? -1,
                        hasTangents ? tangents!.Index(controlPoint, corner, polygon) : -1,
                        hasTangents ? binormals!.Index(controlPoint, corner, polygon) : -1,
                        colours?.Index(controlPoint, corner, polygon) ?? -1,
                        string.Join(",", uvs.Select(uv => uv.Index(controlPoint, corner, polygon))));
                    if (vertexOf.TryGetValue(key, out int vertex))
                        return vertex;
                    vertex = positions.Count;
                    vertexOf.Add(key, vertex);
                    vertexControlPoints.Add(controlPoint);
                    positions.Add(Mirrored(controlPoints, controlPoint));
                    if (normals is not null)
                        vertexNormals.Add(Mirrored(normals.Values, key.Normal));
                    if (hasTangents)
                        vertexTangents.Add(EngineTangent(Mirrored(normals!.Values, key.Normal), Mirrored(tangents!.Values, key.Tangent), Mirrored(binormals!.Values, key.Binormal)));
                    if (colours is not null)
                    {
                        int at = key.Colour * 4;
                        vertexColours.Add(new Color((float)colours.Values[at], (float)colours.Values[at + 1], (float)colours.Values[at + 2], (float)colours.Values[at + 3]));
                    }
                    for (int channel = 0; channel < uvs.Count; channel++)
                    {
                        int at = uvs[channel].Index(controlPoint, corner, polygon) * 2;
                        vertexUvs[channel].AddRange([(float)uvs[channel].Values[at], (float)uvs[channel].Values[at + 1]]);
                    }
                    return vertex;
                }
            }

            var mesh = new Mesh { Positions = [.. positions] };
            if (normals is not null)
                mesh.Normals = [.. vertexNormals];
            if (vertexTangents.Count > 0)
                mesh.Tangents = [.. vertexTangents];
            if (colours is not null)
                mesh.Colors = [.. vertexColours];
            foreach (List<float> channel in vertexUvs)
                mesh.UvChannels.Add(new UvChannel(2, [.. channel]));
            mesh.Submeshes.AddRange(submeshes);
            AddSkin(mesh, vertexControlPoints);
            AddBlendShapes(mesh, vertexControlPoints);
            return mesh;
        }

        private static void ReplaceIndices(List<Submesh> submeshes, SubmeshTopology topology, List<int>? indices)
        {
            if (indices is null)
                return;
            int at = submeshes.FindLastIndex(submesh => submesh.Topology == topology && submesh.Indices.Length == 0);
            submeshes[at] = new Submesh(topology, [.. indices]);
        }

        private int MaterialOf(int polygon) => materials is null ? 0 : materials[materials.Length == 1 ? 0 : polygon];

        private void ReadPolygons()
        {
            int[] indices = FbxScene.Ints(geometry.Child("PolygonVertexIndex"), "PolygonVertexIndex") ?? throw new InvalidDataException("The geometry has no PolygonVertexIndex array.");
            int controlPointCount = controlPoints.Length / 3;
            var current = new List<int>();
            var currentCorners = new List<int>();
            for (int corner = 0; corner < indices.Length; corner++)
            {
                int index = indices[corner];
                bool last = index < 0;
                int controlPoint = last ? ~index : index;
                if (controlPoint >= controlPointCount)
                    throw new InvalidDataException($"Polygon corner {corner} names vertex {controlPoint}; the geometry has {controlPointCount}.");
                current.Add(controlPoint);
                currentCorners.Add(corner);
                if (last)
                {
                    polygons.Add([.. current]);
                    polygonCorners.Add([.. currentCorners]);
                    current.Clear();
                    currentCorners.Clear();
                }
            }
            if (current.Count > 0)
                throw new InvalidDataException("The last polygon has no end marker (a negative index).");
        }

        // Assimp reads the elements each Layer names, in file order: the first normal, tangent, binormal and material
        // element, every UV element (at most 8) and every colour element (at most 8, of which the engine keeps the first).
        private void ReadLayers()
        {
            int colourSets = 0;
            foreach (FbxNode layer in geometry.Children.Where(child => child.Name == "Layer"))
            {
                foreach (FbxNode reference in layer.Children.Where(child => child.Name == "LayerElement"))
                {
                    string type = FbxScene.Text(reference.Child("Type")) ?? "";
                    long typedIndex = FbxScene.Integer(reference.Child("TypedIndex")) ?? 0;
                    FbxNode? element = geometry.Children.FirstOrDefault(child => child.Name == type && child.Properties.Count > 0 && FbxScene.AsLong(child.Properties[0]) == typedIndex);
                    if (element is null)
                    {
                        warnings.Add($"A layer names {type} {typedIndex}, which the geometry does not have.");
                        continue;
                    }
                    switch (type)
                    {
                        case "LayerElementNormal" when normals is null:
                            normals = LayerData.Read(element, "Normals", 3, this);
                            break;
                        case "LayerElementTangent" when tangents is null:
                            tangents = LayerData.Read(element, "Tangents", 3, this);
                            break;
                        case "LayerElementBinormal" when binormals is null:
                            binormals = LayerData.Read(element, "Binormals", 3, this);
                            break;
                        case "LayerElementUV" when uvs.Count < 8:
                            uvs.Add(LayerData.Read(element, "UV", 2, this));
                            break;
                        case "LayerElementColor":
                            if (colourSets++ == 0)
                                colours = LayerData.Read(element, "Colors", 4, this);
                            else
                                ledger.Add(ColourSetsBeyondFirst);
                            break;
                        case "LayerElementMaterial" when materials is null:
                            ReadMaterials(element);
                            break;
                    }
                }
            }
        }

        private void ReadMaterials(FbxNode element)
        {
            string mapping = FbxScene.Text(element.Child("MappingInformationType")) ?? "";
            int[] values = FbxScene.Ints(element.Child("Materials"), "Materials") ?? [];
            if (mapping == "AllSame" && values.Length > 0)
                materials = [values[0]];
            else if (mapping == "ByPolygon" && values.Length == polygons.Count)
                materials = values;
            else
                throw new InvalidDataException($"The material layer maps {values.Length} values {mapping}; the geometry has {polygons.Count} polygons.");
        }

        public int PolygonCount => polygons.Count;
        public int CornerCount => polygonCorners.Sum(corners => corners.Length);
        public int ControlPointCount => controlPoints.Length / 3;

        private void AddSkin(Mesh mesh, List<int> vertexControlPoints)
        {
            FbxNode? skin = scene.Children(geometry).FirstOrDefault(child => child.Name == "Deformer" && FbxScene.Kind(child) == "Skin");
            if (skin is null)
                return;
            var influences = Enumerable.Range(0, ControlPointCount).Select(_ => new List<(int Joint, float Weight)>()).ToArray();
            foreach (FbxNode cluster in scene.Children(skin).Where(child => child.Name == "Deformer" && FbxScene.Kind(child) == "Cluster"))
            {
                int[] indices = FbxScene.Ints(cluster.Child("Indexes"), "Indexes") ?? [];
                double[] weights = FbxScene.Doubles(cluster.Child("Weights"), "Weights") ?? [];
                // Assimp makes no bone of a cluster that weights nothing.
                if (indices.Length == 0)
                    continue;
                if (weights.Length != indices.Length)
                    throw new InvalidDataException($"Cluster '{FbxScene.ObjectName(cluster)}' has {indices.Length} indices and {weights.Length} weights.");
                FbxNode bone = scene.Children(cluster).FirstOrDefault(child => child.Name == "Model")
                    ?? throw new InvalidDataException($"Cluster '{FbxScene.ObjectName(cluster)}' names no bone.");
                double[] transform = FbxScene.Doubles(cluster.Child("Transform"), "Transform") is { Length: 16 } values
                    ? values : throw new InvalidDataException($"Cluster '{FbxScene.ObjectName(cluster)}' has no 4x4 Transform.");
                // Measured on the engine's Assimp: the bone offset is the cluster's Transform alone; TransformLink and the
                // mesh node's own transform do not enter it.
                int boneIndex = mesh.Bones.Count;
                mesh.Bones.Add(new Bone(FbxScene.ObjectName(bone), EngineImport.MirroredColumnMajor([.. transform.Select(value => (float)value)], 0)));
                for (int index = 0; index < indices.Length; index++)
                {
                    if (indices[index] < 0 || indices[index] >= ControlPointCount)
                        throw new InvalidDataException($"Cluster '{FbxScene.ObjectName(cluster)}' weights vertex {indices[index]}; the geometry has {ControlPointCount}.");
                    influences[indices[index]].Add((boneIndex, (float)weights[index]));
                }
            }
            if (mesh.Bones.Count == 0)
                return;
            mesh.BoneBindings = [.. vertexControlPoints.Select(controlPoint =>
            {
                bool trimmed = influences[controlPoint].Count > EngineImport.SlotCount;
                if (trimmed)
                    ledger.Add(BoneInfluencesOver4);
                return EngineImport.Binding(influences[controlPoint], normalize: trimmed && influenceTrim == BoneInfluenceTrim.Renormalize);
            })];
        }

        // PerChannel: a channel is one blendshape, named as the author named it, and each shape in it is a frame at its
        // full weight. PerShapeAsImported: Assimp makes an anim mesh of every shape named "channel.shape", and
        // ModelImporter.ImportMesh makes each one a blendshape with a single frame at weight 1.
        private void AddBlendShapes(Mesh mesh, List<int> vertexControlPoints)
        {
            var taken = new HashSet<string>(StringComparer.Ordinal);
            foreach (FbxNode deformer in scene.Children(geometry).Where(child => child.Name == "Deformer" && FbxScene.Kind(child) == "BlendShape"))
            {
                foreach (FbxNode channel in scene.Children(deformer).Where(child => child.Name == "Deformer" && FbxScene.Kind(child) == "BlendShapeChannel"))
                {
                    FbxNode[] shapes = [.. scene.Children(channel).Where(child => child.Name == "Geometry" && FbxScene.Kind(child) == "Shape")];
                    if (shapes.Length == 0)
                        continue;
                    if (blendShapeLayout == FbxBlendShapeLayout.PerShapeAsImported)
                    {
                        foreach (FbxNode shape in shapes)
                            mesh.BlendShapes.Add(SingleFrameShape(UniqueName($"{FbxScene.ObjectName(channel)}.{FbxScene.ObjectName(shape)}", taken), Frame(shape, 1f, vertexControlPoints, mesh)));
                        continue;
                    }
                    double[] fullWeights = FbxScene.Doubles(channel.Child("FullWeights"), "FullWeights") ?? [];
                    if (shapes.Length > 1 && fullWeights.Length < shapes.Length)
                        throw new InvalidDataException($"Blendshape channel '{FbxScene.ObjectName(channel)}' has {shapes.Length} shapes and {fullWeights.Length} full weights.");
                    var blendShape = new BlendShape(UniqueName(FbxScene.ObjectName(channel), taken));
                    for (int shape = 0; shape < shapes.Length; shape++)
                        blendShape.Frames.Add(Frame(shapes[shape], shapes.Length == 1 ? 1f : (float)(fullWeights[shape] / 100.0), vertexControlPoints, mesh));
                    blendShape.HasNormals = blendShape.Frames.All(frame => frame.NormalDeltas is not null);
                    if (!blendShape.HasNormals)
                        foreach (BlendShapeFrame frame in blendShape.Frames)
                            frame.NormalDeltas = null;
                    mesh.BlendShapes.Add(blendShape);
                }
            }
        }

        // ModelImporter.ImportMesh appends an underscore to a name already taken.
        private static string UniqueName(string name, HashSet<string> taken)
        {
            while (!taken.Add(name))
                name += "_";
            return name;
        }

        private static BlendShape SingleFrameShape(string name, BlendShapeFrame frame)
        {
            var blendShape = new BlendShape(name) { HasNormals = frame.NormalDeltas is not null };
            blendShape.Frames.Add(frame);
            return blendShape;
        }

        private BlendShapeFrame Frame(FbxNode shape, float weight, List<int> vertexControlPoints, Mesh mesh)
        {
            int[] indices = FbxScene.Ints(shape.Child("Indexes"), "Indexes") ?? [];
            double[] offsets = FbxScene.Doubles(shape.Child("Vertices"), "Vertices") ?? [];
            double[]? normalOffsets = FbxScene.Doubles(shape.Child("Normals"), "Normals");
            if (offsets.Length != indices.Length * 3 || (normalOffsets is not null && normalOffsets.Length != indices.Length * 3))
                throw new InvalidDataException($"Shape '{FbxScene.ObjectName(shape)}' has {indices.Length} indices, {offsets.Length} vertex and {normalOffsets?.Length ?? 0} normal components.");
            var positionByControlPoint = new Dictionary<int, Float3>();
            var normalByControlPoint = new Dictionary<int, Float3>();
            for (int index = 0; index < indices.Length; index++)
            {
                if (indices[index] < 0 || indices[index] >= ControlPointCount)
                    throw new InvalidDataException($"Shape '{FbxScene.ObjectName(shape)}' moves vertex {indices[index]}; the geometry has {ControlPointCount}.");
                positionByControlPoint[indices[index]] = Mirrored(offsets, index);
                if (normalOffsets is not null)
                    normalByControlPoint[indices[index]] = Mirrored(normalOffsets, index);
            }
            bool hasNormals = normalOffsets is not null && mesh.Normals is not null;
            return new BlendShapeFrame(weight)
            {
                PositionDeltas = [.. vertexControlPoints.Select(controlPoint => positionByControlPoint.GetValueOrDefault(controlPoint))],
                NormalDeltas = hasNormals ? [.. vertexControlPoints.Select(controlPoint => normalByControlPoint.GetValueOrDefault(controlPoint))] : null,
            };
        }

        private static Float3 Mirrored(double[] values, int index) => new(-(float)values[index * 3], (float)values[index * 3 + 1], (float)values[index * 3 + 2]);

        // ImportMesh takes the handedness from the mirrored normal, tangent and bitangent the file holds.
        private static Float4 EngineTangent(Float3 normal, Float3 tangent, Float3 bitangent)
        {
            Float3 cross = new(normal.Y * tangent.Z - normal.Z * tangent.Y, normal.Z * tangent.X - normal.X * tangent.Z, normal.X * tangent.Y - normal.Y * tangent.X);
            float dot = cross.X * bitangent.X + cross.Y * bitangent.Y + cross.Z * bitangent.Z;
            return new Float4(tangent.X, tangent.Y, tangent.Z, dot <= 0f ? 1f : -1f);
        }
    }

    // One layer element: its values and how a polygon corner finds its value among them.
    private sealed class LayerData(double[] values, int[]? indices, string mapping)
    {
        public double[] Values { get; } = values;

        public static LayerData Read(FbxNode element, string valuesName, int components, MeshBuilder geometry)
        {
            string mapping = FbxScene.Text(element.Child("MappingInformationType")) ?? "";
            string reference = FbxScene.Text(element.Child("ReferenceInformationType")) ?? "";
            double[] values = FbxScene.Doubles(element.Child(valuesName), valuesName) ?? [];
            if (values.Length % components != 0)
                throw new InvalidDataException($"{element.Name} has {values.Length} values, not a multiple of {components}.");
            int[]? indices = reference switch
            {
                "Direct" => null,
                "IndexToDirect" or "Index" => FbxScene.Ints(element.Child(IndexName(valuesName)), IndexName(valuesName)) ?? [],
                _ => throw new InvalidDataException($"{element.Name} has reference type '{reference}'."),
            };
            int expected = mapping switch
            {
                "ByPolygonVertex" => geometry.CornerCount,
                "ByVertice" or "ByVertex" => geometry.ControlPointCount,
                "ByPolygon" => geometry.PolygonCount,
                "AllSame" => 1,
                _ => throw new InvalidDataException($"{element.Name} has mapping type '{mapping}'."),
            };
            int count = indices?.Length ?? values.Length / components;
            if (count < expected)
                throw new InvalidDataException($"{element.Name} maps {count} values {mapping}; the geometry needs {expected}.");
            int valueCount = values.Length / components;
            if (indices is not null && indices.Any(index => index < 0 || index >= valueCount))
                throw new InvalidDataException($"{element.Name} indexes a value outside its {valueCount}.");
            return new LayerData(values, indices, mapping);
        }

        private static string IndexName(string valuesName) => valuesName switch
        {
            "Colors" => "ColorIndex",
            "Normals" => "NormalsIndex",
            "Tangents" => "TangentsIndex",
            "Binormals" => "BinormalsIndex",
            _ => valuesName + "Index",
        };

        public int Index(int controlPoint, int corner, int polygon)
        {
            int slot = mapping switch
            {
                "ByPolygonVertex" => corner,
                "ByVertice" or "ByVertex" => controlPoint,
                "ByPolygon" => polygon,
                _ => 0,
            };
            return indices is null ? slot : indices[slot];
        }
    }
}
