using System.Globalization;
using System.Text.Json;
using Resonite.Assets.Conversion;
using Resonite.Assets.Meshes;
using Resonite.Assets.Values;

namespace Resonite.Assets.Gltf;

public enum BoneInfluenceTrim
{
    // The four largest influences, scaled to sum to one as the engine's BoneBinding.Normalize does.
    Renormalize,
    // The four largest influences with their weights unchanged.
    KeepWeights,
}

public sealed class GltfMeshOptions
{
    public int? MeshIndex { get; init; }
    public string? MeshName { get; init; }
    public IReadOnlyCollection<string> AllowedLosses { get; init; } = [];
    public BoneInfluenceTrim InfluenceTrim { get; init; } = BoneInfluenceTrim.Renormalize;
    // COLOR_0 is linear in glTF. Linear stores it as it is, so the package shows the colours the author meant. sRGB stores
    // the same values under the sRGB profile, which the renderer linearises again: the colours the model importer gives
    // (vertex-colours-linearised-twice). sRGBAlpha is refused.
    public ColorProfile VertexColourProfile { get; init; } = ColorProfile.Linear;
}

public sealed record GltfMeshConversion(Mesh Mesh, IReadOnlyList<ConversionLoss> Losses, IReadOnlyList<string> Warnings);

// One glTF mesh as the MeshX Resonite's model importer makes of it (FrooxEngine.ModelImporter with Assimp):
// X is negated to reach the engine's left-handed space, triangles are reversed, V becomes 1 - V, and the
// inverse bind matrices are mirrored the same way. Vertex order and triangle order are kept as the file has them,
// and so are values the importer would round or drop: blendshape deltas, weights of up to four influences, tiny weights.
// Vertex colours keep the profile glTF gives them unless the options ask for the importer's double conversion.
public static class GltfToMesh
{
    public const string BoneInfluencesOver4 = "bone-influences-over-4";
    public const string ColourSetsBeyondFirst = "colour-sets-beyond-first";
    public const string LinePrimitives = "line-primitives";
    public const string MorphTargetAttributes = "morph-target-attributes";
    public const string UnskinnedJoints = "unskinned-joints";
    public const string CustomAttributes = "custom-attributes";
    public const string UvFlipRounding = "uv-flip-rounding";
    public const string TangentHandedness = "tangent-handedness";

    public static IReadOnlyList<string> LossNames { get; } = [BoneInfluencesOver4, ColourSetsBeyondFirst, CustomAttributes, LinePrimitives, MorphTargetAttributes, TangentHandedness, UnskinnedJoints, UvFlipRounding];

    private const int TrianglesMode = 4;
    private const int PointsMode = 0;
    private const int StripMode = 5;
    private const int FanMode = 6;
    private const int SlotCount = 4;

    public static GltfMeshConversion Convert(string path, GltfMeshOptions? options = null)
    {
        using GltfFile file = GltfFile.Read(path);
        return Convert(file, options);
    }

    public static GltfMeshConversion Convert(GltfFile file, GltfMeshOptions? options = null)
    {
        options ??= new GltfMeshOptions();
        if (options.VertexColourProfile is not (ColorProfile.Linear or ColorProfile.sRGB))
            throw new ArgumentException($"Vertex colours are stored as Linear or sRGB, not {options.VertexColourProfile}.", nameof(options));
        var ledger = new LossLedger(LossNames, options.AllowedLosses);
        int meshIndex = SelectMesh(file, options);
        JsonElement meshElement = file.Item("meshes", meshIndex);
        int? skin = FindSkin(file, meshIndex, out bool skinsDisagree);

        var builder = new MeshBuilder(file, skin, ledger, options.InfluenceTrim);
        foreach (JsonElement primitive in meshElement.GetProperty("primitives").EnumerateArray())
            builder.AddPrimitive(primitive);
        Mesh mesh = builder.Build(TargetNames(meshElement));
        if (mesh.Colors is not null)
            mesh.ColorProfile = options.VertexColourProfile;
        mesh.Validate();

        IReadOnlyList<ConversionLoss> losses = ledger.RequireAllowed();
        return new GltfMeshConversion(mesh, losses, SceneWarnings(file, meshIndex, meshElement, skinsDisagree));
    }

    private static int SelectMesh(GltfFile file, GltfMeshOptions options)
    {
        int count = file.Count("meshes");
        if (options.MeshIndex is int index)
            return index >= 0 && index < count ? index : throw new ArgumentException($"Mesh {index} does not exist; the file has {count}.");
        if (options.MeshName is string name)
        {
            int[] matches = [.. Enumerable.Range(0, count).Where(candidate => NameOf(file.Item("meshes", candidate)) == name)];
            return matches.Length == 1 ? matches[0] : throw new ArgumentException($"{matches.Length} meshes are named '{name}'.");
        }
        return count switch
        {
            1 => 0,
            0 => throw new InvalidDataException("The file has no meshes."),
            _ => throw new ArgumentException($"The file has {count} meshes ({string.Join(", ", Enumerable.Range(0, count).Select(candidate => $"{candidate}: '{NameOf(file.Item("meshes", candidate))}'"))}); choose one by index or name."),
        };
    }

    private static int? FindSkin(GltfFile file, int meshIndex, out bool skinsDisagree)
    {
        int?[] skins = [.. Enumerable.Range(0, file.Count("nodes"))
            .Select(node => file.Item("nodes", node))
            .Where(node => node.TryGetProperty("mesh", out JsonElement mesh) && mesh.GetInt32() == meshIndex)
            .Select(node => node.TryGetProperty("skin", out JsonElement skin) ? skin.GetInt32() : (int?)null)];
        skinsDisagree = skins.Distinct().Count() > 1;
        return skins.FirstOrDefault(skin => skin is not null);
    }

    internal static string[] TargetNames(JsonElement mesh) =>
        mesh.TryGetProperty("extras", out JsonElement extras) && extras.ValueKind == JsonValueKind.Object && extras.TryGetProperty("targetNames", out JsonElement names)
            ? [.. names.EnumerateArray().Select(name => name.GetString() ?? "")]
            : [];

    // A node that only places this mesh at the origin adds nothing a MeshX leaves out.
    private static bool IsBareHolder(JsonElement node, int meshIndex) =>
        node.TryGetProperty("mesh", out JsonElement mesh) && mesh.GetInt32() == meshIndex
        && !node.TryGetProperty("children", out _) && !node.TryGetProperty("matrix", out _)
        && !node.TryGetProperty("translation", out _) && !node.TryGetProperty("rotation", out _) && !node.TryGetProperty("scale", out _);

    private static string NameOf(JsonElement element) => element.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? "" : "";

    private static List<string> SceneWarnings(GltfFile file, int meshIndex, JsonElement mesh, bool skinsDisagree)
    {
        var dropped = new List<string>();
        void Count(int amount, string singular, string plural)
        {
            if (amount > 0)
                dropped.Add($"{amount} {(amount == 1 ? singular : plural)}");
        }
        Count(file.Count("materials"), "material", "materials");
        Count(file.Count("textures"), "texture", "textures");
        Count(file.Count("animations"), "animation", "animations");
        Count(file.Count("meshes") - 1, "other mesh", "other meshes");
        Count(file.Count("cameras"), "camera", "cameras");
        Count(Enumerable.Range(0, file.Count("nodes")).Count(node => !IsBareHolder(file.Item("nodes", node), meshIndex)), "node with its transform", "nodes with their transforms");
        if (file.Root.TryGetProperty("extensions", out JsonElement extensions) && extensions.TryGetProperty("KHR_lights_punctual", out JsonElement lights) && lights.TryGetProperty("lights", out JsonElement lightList))
            Count(lightList.GetArrayLength(), "light", "lights");
        if (mesh.TryGetProperty("weights", out JsonElement weights))
            Count(weights.GetArrayLength(), "default blendshape weight", "default blendshape weights");
        var warnings = new List<string>();
        if (dropped.Count > 0)
            warnings.Add($"Mesh {meshIndex} is converted alone; the file's {string.Join(", ", dropped)} are not part of a MeshX. A working Resonite item is a saved object (BRSON) or a ResonitePackage, which carry them.");
        if (skinsDisagree)
            warnings.Add($"Mesh {meshIndex} is used by nodes with different skins; the first skin is used.");
        return warnings;
    }

    private sealed class MeshBuilder(GltfFile file, int? skin, LossLedger ledger, BoneInfluenceTrim influenceTrim)
    {
        private readonly List<Float3> positions = [];
        private readonly List<Float3?> normals = [];
        private readonly List<Float4?> tangents = [];
        private readonly List<Color?> colors = [];
        private readonly List<List<Float2?>> uvChannels = [];
        private readonly List<List<(int Joint, float Weight)>> influences = [];
        private readonly List<Submesh> submeshes = [];
        private readonly List<TargetData> targets = [];
        private readonly Dictionary<string, int> sharedVertexBase = [];
        private bool anyJoints;

        private sealed class TargetData
        {
            public List<Float3> Positions { get; } = [];
            public List<Float3?> Normals { get; } = [];
            public List<Float3?> Tangents { get; } = [];
        }

        public void AddPrimitive(JsonElement primitive)
        {
            int mode = primitive.TryGetProperty("mode", out JsonElement modeElement) ? modeElement.GetInt32() : TrianglesMode;
            if (mode is not (PointsMode or TrianglesMode or StripMode or FanMode))
            {
                ledger.Add(LinePrimitives);
                return;
            }
            JsonElement attributes = primitive.GetProperty("attributes");
            string vertexKey = VertexKey(primitive);
            if (!sharedVertexBase.TryGetValue(vertexKey, out int vertexBase))
            {
                vertexBase = positions.Count;
                sharedVertexBase[vertexKey] = vertexBase;
                AddVertices(attributes);
                AddTargets(primitive, vertexBase);
            }
            int vertexCount = file.AccessorCount(attributes.GetProperty("POSITION").GetInt32());
            uint[] indices = primitive.TryGetProperty("indices", out JsonElement indexAccessor)
                ? file.ReadUnsigned(indexAccessor.GetInt32())
                : [.. Enumerable.Range(0, vertexCount).Select(index => (uint)index)];
            if (indices.Any(index => index >= vertexCount))
                throw new InvalidDataException($"A primitive index is outside its {vertexCount} vertices.");
            submeshes.Add(mode == PointsMode
                ? new Submesh(SubmeshTopology.Points, [.. indices.Select(index => vertexBase + (int)index)])
                : new Submesh(SubmeshTopology.Triangles, EngineTriangles(Triangles(indices, mode), vertexBase)));
        }

        // Primitives that name the same accessor for every attribute and morph target share their vertices.
        private static string VertexKey(JsonElement primitive)
        {
            static string Pairs(JsonElement attributes) =>
                string.Join(",", attributes.EnumerateObject().Select(attribute => $"{attribute.Name}={attribute.Value.GetInt32()}").Order(StringComparer.Ordinal));
            string targets = primitive.TryGetProperty("targets", out JsonElement list) ? string.Join("|", list.EnumerateArray().Select(Pairs)) : "";
            return Pairs(primitive.GetProperty("attributes")) + ";" + targets;
        }

        private void AddVertices(JsonElement attributes)
        {
            int count = file.AccessorCount(attributes.GetProperty("POSITION").GetInt32());
            float[] position = Read(attributes, "POSITION", count, 3)!;
            float[]? normal = Read(attributes, "NORMAL", count, 3);
            float[]? tangent = normal is null ? null : Read(attributes, "TANGENT", count, 4);
            float[]? color = Read(attributes, "COLOR_0", count, 3, 4);
            int colorComponents = attributes.TryGetProperty("COLOR_0", out JsonElement colorAccessor) ? file.AccessorComponents(colorAccessor.GetInt32()) : 0;
            List<float[]> texcoords = [];
            for (int channel = 0; Read(attributes, $"TEXCOORD_{channel}", count, 2) is float[] values; channel++)
                texcoords.Add(values);
            List<(uint[] Joints, float[] Weights)> skinSets = [];
            for (int set = 0; attributes.TryGetProperty($"JOINTS_{set}", out JsonElement joints) && attributes.TryGetProperty($"WEIGHTS_{set}", out JsonElement weights); set++)
            {
                RequireShape(joints.GetInt32(), $"JOINTS_{set}", count, SlotCount);
                skinSets.Add((file.ReadUnsigned(joints.GetInt32()), Read(attributes, $"WEIGHTS_{set}", count, SlotCount)!));
            }
            CountUnsupportedAttributes(attributes, texcoords.Count, skinSets.Count, count);
            if (skinSets.Count > 0 && skin is null)
            {
                ledger.Add(UnskinnedJoints);
                skinSets.Clear();
            }
            anyJoints |= skinSets.Count > 0;
            while (uvChannels.Count < texcoords.Count)
                uvChannels.Add([.. Enumerable.Repeat<Float2?>(null, positions.Count)]);

            for (int vertex = 0; vertex < count; vertex++)
            {
                positions.Add(Mirror(position, vertex));
                normals.Add(normal is null ? null : Mirror(normal, vertex));
                tangents.Add(tangent is null ? null : EngineTangent(normal!, tangent, vertex));
                if (tangent is not null && tangents[^1]!.Value.W != tangent[vertex * 4 + 3])
                    ledger.Add(TangentHandedness);
                colors.Add(color is null ? null : colorComponents == 4
                    ? new Color(color[vertex * 4], color[vertex * 4 + 1], color[vertex * 4 + 2], color[vertex * 4 + 3])
                    : new Color(color[vertex * 3], color[vertex * 3 + 1], color[vertex * 3 + 2], 1f));
                for (int channel = 0; channel < uvChannels.Count; channel++)
                    uvChannels[channel].Add(channel < texcoords.Count ? new Float2(texcoords[channel][vertex * 2], FlippedV(texcoords[channel][vertex * 2 + 1])) : null);
                influences.Add(Influences(skinSets, vertex));
            }
        }

        private float FlippedV(float v)
        {
            float flipped = 1f - v;
            if (!UvFlip.Reverses(v, flipped))
                ledger.Add(UvFlipRounding);
            return flipped;
        }

        private void CountUnsupportedAttributes(JsonElement attributes, int texcoordCount, int skinSetCount, int vertexCount)
        {
            foreach (JsonProperty attribute in attributes.EnumerateObject())
            {
                string name = attribute.Name;
                if (name.StartsWith("COLOR_", StringComparison.Ordinal) && name != "COLOR_0")
                    ledger.Add(ColourSetsBeyondFirst);
                else if (name.StartsWith('_') || !IsKnownAttribute(name, texcoordCount, skinSetCount))
                    ledger.Add(CustomAttributes);
            }
        }

        private static bool IsKnownAttribute(string name, int texcoordCount, int skinSetCount) =>
            name is "POSITION" or "NORMAL" or "TANGENT" or "COLOR_0"
            || (TrySuffix(name, "TEXCOORD_", out int texcoord) && texcoord < texcoordCount)
            || (TrySuffix(name, "JOINTS_", out int joints) && joints < skinSetCount)
            || (TrySuffix(name, "WEIGHTS_", out int weights) && weights < skinSetCount)
            || name.StartsWith("COLOR_", StringComparison.Ordinal);

        private static bool TrySuffix(string name, string prefix, out int number)
        {
            number = -1;
            // ASCII digits only, so every language reads the same names: no sign, spaces or other scripts' digits.
            return name.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(name.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out number);
        }

        // Every attribute is read for each of the primitive's vertices, so a shorter or wider accessor is refused rather than read past.
        private float[]? Read(JsonElement attributes, string name, int vertexCount, params int[] components)
        {
            if (!attributes.TryGetProperty(name, out JsonElement accessor))
                return null;
            RequireShape(accessor.GetInt32(), name, vertexCount, components);
            return file.ReadFloats(accessor.GetInt32());
        }

        private void RequireShape(int accessor, string name, int vertexCount, params int[] components)
        {
            int count = file.AccessorCount(accessor);
            if (count != vertexCount)
                throw new InvalidDataException($"{name} has {count} elements; POSITION has {vertexCount}.");
            int found = file.AccessorComponents(accessor);
            if (!components.Contains(found))
                throw new InvalidDataException($"{name} has {found} components; expected {string.Join(" or ", components)}.");
        }

        // Assimp adds every positive influence bone by bone, in joint order, and the engine keeps four by BoneBinding.AddBone.
        private static List<(int Joint, float Weight)> Influences(List<(uint[] Joints, float[] Weights)> skinSets, int vertex)
        {
            var found = new List<(int Joint, float Weight)>();
            foreach ((uint[] joints, float[] weights) in skinSets)
                for (int slot = 0; slot < SlotCount; slot++)
                {
                    float weight = weights[vertex * SlotCount + slot];
                    if (!float.IsFinite(weight))
                        throw new InvalidDataException($"Vertex {vertex} has a weight of {weight}; weights must be finite.");
                    // A joint past int.MaxValue becomes int.MaxValue, which AddSkin then refuses as a joint the skin lacks.
                    if (weight > 0f)
                        found.Add(((int)Math.Min(joints[vertex * SlotCount + slot], int.MaxValue), weight));
                }
            return [.. found.OrderBy(influence => influence.Joint)];
        }

        private void AddTargets(JsonElement primitive, int vertexBase)
        {
            int count = file.AccessorCount(primitive.GetProperty("attributes").GetProperty("POSITION").GetInt32());
            JsonElement[] primitiveTargets = primitive.TryGetProperty("targets", out JsonElement list) ? [.. list.EnumerateArray()] : [];
            while (targets.Count < primitiveTargets.Length)
            {
                var added = new TargetData();
                added.Positions.AddRange(Enumerable.Repeat(default(Float3), vertexBase));
                added.Normals.AddRange(Enumerable.Repeat<Float3?>(null, vertexBase));
                added.Tangents.AddRange(Enumerable.Repeat<Float3?>(null, vertexBase));
                targets.Add(added);
            }
            for (int index = 0; index < targets.Count; index++)
            {
                TargetData target = targets[index];
                JsonElement? attributes = index < primitiveTargets.Length ? primitiveTargets[index] : null;
                float[]? position = attributes is JsonElement withPosition ? Read(withPosition, "POSITION", count, 3) : null;
                float[]? normal = attributes is JsonElement withNormal ? Read(withNormal, "NORMAL", count, 3) : null;
                float[]? tangent = attributes is JsonElement withTangent ? Read(withTangent, "TANGENT", count, 3) : null;
                if (attributes is JsonElement all)
                    foreach (JsonProperty attribute in all.EnumerateObject())
                        if (attribute.Name is not ("POSITION" or "NORMAL" or "TANGENT"))
                            ledger.Add(MorphTargetAttributes);
                for (int vertex = 0; vertex < count; vertex++)
                {
                    target.Positions.Add(position is null ? default : Mirror(position, vertex));
                    target.Normals.Add(normal is null ? null : Mirror(normal, vertex));
                    target.Tangents.Add(tangent is null ? null : Mirror(tangent, vertex));
                }
            }
        }

        public Mesh Build(string[] targetNames)
        {
            var mesh = new Mesh { Positions = [.. positions] };
            if (normals.Any(normal => normal is not null))
                mesh.Normals = [.. normals.Select(normal => normal ?? default)];
            if (tangents.Any(tangent => tangent is not null))
                mesh.Tangents = [.. tangents.Select(tangent => tangent ?? default)];
            if (colors.Any(color => color is not null))
            {
                                mesh.Colors = [.. colors.Select(color => color ?? new Color(1f, 1f, 1f, 1f))];
            }
            foreach (List<Float2?> channel in uvChannels)
            {
                while (channel.Count < positions.Count)
                    channel.Add(null);
                mesh.UvChannels.Add(new UvChannel(2, [.. channel.SelectMany(uv => uv is Float2 value ? new[] { value.X, value.Y } : [0f, 0f])]));
            }
            mesh.Submeshes.AddRange(submeshes);
            if (skin is int skinIndex && anyJoints)
                AddSkin(mesh, skinIndex);
            var taken = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < targets.Count; index++)
                mesh.BlendShapes.Add(BlendShapeOf(targets[index], UniqueName(index < targetNames.Length ? targetNames[index] : "", taken), mesh));
            return mesh;
        }

        // ModelImporter.ImportMesh appends "_" to a blendshape name until the mesh has no shape of that name, and the engine's MeshX refuses to load two shapes of one name.
        private static string UniqueName(string name, HashSet<string> taken)
        {
            while (!taken.Add(name))
                name += "_";
            return name;
        }

        private void AddSkin(Mesh mesh, int skinIndex)
        {
            JsonElement skinElement = file.Item("skins", skinIndex);
            int[] joints = [.. skinElement.GetProperty("joints").EnumerateArray().Select(joint => joint.GetInt32())];
            float[]? inverseBindMatrices = null;
            if (skinElement.TryGetProperty("inverseBindMatrices", out JsonElement accessor))
            {
                int matrices = file.AccessorCount(accessor.GetInt32());
                if (file.AccessorComponents(accessor.GetInt32()) != 16 || matrices < joints.Length)
                    throw new InvalidDataException($"The skin has {joints.Length} joints and {matrices} inverse bind matrices.");
                inverseBindMatrices = file.ReadFloats(accessor.GetInt32());
            }
            for (int joint = 0; joint < joints.Length; joint++)
                mesh.Bones.Add(new Bone(BoneName(joints[joint]), inverseBindMatrices is null ? Float4x4.Identity : MirroredMatrix(inverseBindMatrices, joint)));

            var bindings = new BoneBinding[positions.Count];
            for (int vertex = 0; vertex < positions.Count; vertex++)
            {
                List<(int Joint, float Weight)> vertexInfluences = influences[vertex];
                if (vertexInfluences.Any(influence => influence.Joint >= joints.Length))
                    throw new InvalidDataException($"Vertex {vertex} names joint {vertexInfluences.Max(influence => influence.Joint)}; the skin has {joints.Length}.");
                bool trimmed = vertexInfluences.Count > SlotCount;
                if (trimmed)
                    ledger.Add(BoneInfluencesOver4);
                bindings[vertex] = EngineBinding(vertexInfluences, normalize: trimmed && influenceTrim == BoneInfluenceTrim.Renormalize);
            }
            mesh.BoneBindings = bindings;
        }

        private string BoneName(int node)
        {
            JsonElement element = file.Item("nodes", node);
            string name = NameOf(element);
            // Assimp names an unnamed node after its place in the file.
            return name.Length > 0 ? name : $"nodes[{node}]";
        }

        // BoneBinding.AddBone, Sort and FillInEmpty(0), as ModelImporter.ImportMesh leaves every vertex. The engine also
        // normalizes every vertex and drops influences under 0.0001; here only a vertex that lost influences is rescaled.
        private static BoneBinding EngineBinding(List<(int Joint, float Weight)> vertexInfluences, bool normalize)
        {
            int[] bones = [-1, -1, -1, -1];
            float[] weights = new float[SlotCount];
            foreach ((int joint, float weight) in vertexInfluences)
            {
                int smallest = -1;
                float smallestWeight = float.MaxValue;
                for (int slot = 0; slot < SlotCount; slot++)
                    if (weights[slot] < smallestWeight)
                    {
                        smallestWeight = weights[slot];
                        smallest = slot;
                    }
                if (weight > smallestWeight)
                {
                    bones[smallest] = joint;
                    weights[smallest] = weight;
                }
            }
            bool swapped;
            do
            {
                swapped = false;
                for (int slot = 0; slot < SlotCount - 1; slot++)
                    if (weights[slot] < weights[slot + 1])
                    {
                        (bones[slot], bones[slot + 1]) = (bones[slot + 1], bones[slot]);
                        (weights[slot], weights[slot + 1]) = (weights[slot + 1], weights[slot]);
                        swapped = true;
                    }
            }
            while (swapped);
            var binding = new BoneBinding(bones[0], bones[1], bones[2], bones[3], weights[0], weights[1], weights[2], weights[3]);
            if (normalize)
                binding = binding.Normalized();
            return bones.All(bone => bone < 0) ? binding with { BoneIndex0 = 0, Weight0 = 1f } : binding;
        }

        private BlendShape BlendShapeOf(TargetData target, string name, Mesh mesh)
        {
            while (target.Positions.Count < positions.Count)
            {
                target.Positions.Add(default);
                target.Normals.Add(null);
                target.Tangents.Add(null);
            }
            bool hasNormals = target.Normals.Any(normal => normal is not null);
            bool hasTangents = target.Tangents.Any(tangent => tangent is not null);
            var shape = new BlendShape(name) { HasNormals = hasNormals, HasTangents = hasTangents };
            var frame = new BlendShapeFrame(1f)
            {
                PositionDeltas = [.. target.Positions],
                NormalDeltas = hasNormals ? [.. target.Normals.Select(normal => normal ?? default)] : null,
                TangentDeltas = hasTangents ? [.. target.Tangents.Select(tangent => tangent ?? default)] : null,
            };
            shape.Frames.Add(frame);
            return shape;
        }

        private static Float3 Mirror(float[] values, int vertex) => new(-values[vertex * 3], values[vertex * 3 + 1], values[vertex * 3 + 2]);

        // Assimp stores the bitangent as cross(N, T) * w; the engine mirrors all three and recovers w from them.
        private static Float4 EngineTangent(float[] normal, float[] tangent, int vertex)
        {
            Float3 n = new(normal[vertex * 3], normal[vertex * 3 + 1], normal[vertex * 3 + 2]);
            Float3 t = new(tangent[vertex * 4], tangent[vertex * 4 + 1], tangent[vertex * 4 + 2]);
            float handedness = tangent[vertex * 4 + 3];
            Float3 crossNT = Cross(n, t);
            Float3 bitangent = new(crossNT.X * handedness, crossNT.Y * handedness, crossNT.Z * handedness);
            Float3 mirroredNormal = new(-n.X, n.Y, n.Z);
            Float3 mirroredTangent = new(-t.X, t.Y, t.Z);
            Float3 mirroredBitangent = new(-bitangent.X, bitangent.Y, bitangent.Z);
            Float3 engineCross = Cross(mirroredNormal, mirroredTangent);
            float dot = engineCross.X * mirroredBitangent.X + engineCross.Y * mirroredBitangent.Y + engineCross.Z * mirroredBitangent.Z;
            return new Float4(mirroredTangent.X, mirroredTangent.Y, mirroredTangent.Z, dot <= 0f ? 1f : -1f);
        }

        private static Float3 Cross(Float3 a, Float3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

        // glTF stores matrices column by column; the mirror is conjugation by diag(-1, 1, 1, 1), which negates
        // every element in row 0 or column 0 except the corner.
        private static Float4x4 MirroredMatrix(float[] columnMajor, int index)
        {
            float Element(int row, int column)
            {
                float value = columnMajor[index * 16 + column * 4 + row];
                return (row == 0) != (column == 0) ? -value : value;
            }
            return new Float4x4(
                Element(0, 0), Element(0, 1), Element(0, 2), Element(0, 3),
                Element(1, 0), Element(1, 1), Element(1, 2), Element(1, 3),
                Element(2, 0), Element(2, 1), Element(2, 2), Element(2, 3),
                Element(3, 0), Element(3, 1), Element(3, 2), Element(3, 3));
        }

        private static IEnumerable<(uint A, uint B, uint C)> Triangles(uint[] indices, int mode)
        {
            switch (mode)
            {
                case TrianglesMode:
                    if (indices.Length % 3 != 0)
                        throw new InvalidDataException($"A triangle primitive has {indices.Length} indices.");
                    for (int corner = 0; corner < indices.Length; corner += 3)
                        yield return (indices[corner], indices[corner + 1], indices[corner + 2]);
                    break;
                case StripMode:
                    for (int start = 0; start + 2 < indices.Length; start++)
                        yield return start % 2 == 0
                            ? (indices[start], indices[start + 1], indices[start + 2])
                            : (indices[start], indices[start + 2], indices[start + 1]);
                    break;
                case FanMode:
                    for (int start = 1; start + 1 < indices.Length; start++)
                        yield return (indices[start], indices[start + 1], indices[0]);
                    break;
            }
        }

        // Assimp's FlipWindingOrder reverses every face, so (a, b, c) becomes (c, b, a).
        private static int[] EngineTriangles(IEnumerable<(uint A, uint B, uint C)> triangles, int vertexBase) =>
            [.. triangles.SelectMany(triangle => new[] { vertexBase + (int)triangle.C, vertexBase + (int)triangle.B, vertexBase + (int)triangle.A })];
    }
}

// The importer stores V as 1 - V. Below 0.5 a float is finer than it is near 1, so some values do not come back.
internal static class UvFlip
{
    public static bool Reverses(float original, float flipped) => BitConverter.SingleToInt32Bits(1f - flipped) == BitConverter.SingleToInt32Bits(original);
}
