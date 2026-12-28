using System.Globalization;
using System.Text.Json;
using Resonite.Assets.Conversion;
using Resonite.Assets.Meshes;
using Resonite.Assets.Values;
using static Resonite.Assets.Conversion.EngineImport;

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
    public const int NoSkin = -1;
    /// <summary>The skin to bind or NoSkin, unset for the first skin among the nodes that place the mesh.</summary>
    public int? SkinIndex { get; init; }
    public IReadOnlyCollection<string> AllowedLosses { get; init; } = [];
    public BoneInfluenceTrim InfluenceTrim { get; init; } = BoneInfluenceTrim.Renormalize;
    /// <summary>sRGB gives the import's result (vertex-colours-linearised-twice), Linear the colours as authored.</summary>
    public ColorProfile VertexColourProfile { get; init; } = ColorProfile.Linear;
    /// <summary>Leaves out the vertices no point, line or triangle uses and reads only the rest.</summary>
    public bool LeaveOutUnusedVertices { get; init; }
}

// The nodes that place one mesh: their first skin, whether skins differ and how many only hold it.
internal readonly record struct MeshPlacement(int? FirstNodeSkin, int? Skin, bool SkinsDisagree, int BareHolders)
{
    public static Dictionary<int, MeshPlacement> ByMesh(GltfFile file)
    {
        var placements = new Dictionary<int, MeshPlacement>();
        for (int index = 0; index < file.Count("nodes"); index++)
        {
            JsonElement node = file.Item("nodes", index);
            if (!node.TryGetProperty("mesh", out JsonElement mesh))
                continue;
            int meshIndex = mesh.GetInt32();
            int? skin = node.TryGetProperty("skin", out JsonElement named) ? named.GetInt32() : null;
            MeshPlacement found = placements.TryGetValue(meshIndex, out MeshPlacement earlier) ? earlier : new MeshPlacement(skin, null, false, 0);
            placements[meshIndex] = found with
            {
                Skin = found.Skin ?? skin,
                SkinsDisagree = found.SkinsDisagree || skin != found.FirstNodeSkin,
                BareHolders = found.BareHolders + (IsBare(node) ? 1 : 0),
            };
        }
        return placements;
    }

    // A node that only places a mesh at the origin adds nothing a MeshX leaves out.
    private static bool IsBare(JsonElement node) =>
        !node.TryGetProperty("children", out _) && !node.TryGetProperty("matrix", out _)
        && !node.TryGetProperty("translation", out _) && !node.TryGetProperty("rotation", out _) && !node.TryGetProperty("scale", out _);
}

public sealed record GltfMeshConversion(Mesh Mesh, IReadOnlyList<ConversionLoss> Losses, IReadOnlyList<string> Warnings)
{
    public int UnusedVerticesLeftOut { get; init; }
}

// What one JOINTS_n and WEIGHTS_n pair holds over all its vertices, to refuse damage in unused ones.
internal sealed record SkinSetValues(long HighestJoint, int FirstNotFinite, float NotFiniteWeight, bool HugeWeight);

/// <summary>One glTF mesh as the MeshX Resonite's model import makes, keeping what the import would change.</summary>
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
        bool skinsDisagree = false;
        int? skin;
        if (options.SkinIndex is int chosen)
            skin = ChosenSkin(file, chosen);
        else
            (_, skin, skinsDisagree, _) = file.PlacementOf(meshIndex);

        var builder = new MeshBuilder(file, meshElement, skin, ledger, options);
        foreach (JsonElement primitive in meshElement.GetProperty("primitives").EnumerateArray())
            builder.AddPrimitive(primitive);
        Mesh mesh = builder.Build(TargetNames(meshElement));
        if (mesh.Colors is not null)
            mesh.ColorProfile = options.VertexColourProfile;
        mesh.Validate();

        IReadOnlyList<ConversionLoss> losses = ledger.RequireAllowed();
        return new GltfMeshConversion(mesh, losses, SceneWarnings(file, meshIndex, meshElement, skinsDisagree))
        {
            UnusedVerticesLeftOut = builder.LeftOut,
        };
    }

    private static int SelectMesh(GltfFile file, GltfMeshOptions options)
    {
        int count = file.Count("meshes");
        if (options.MeshIndex is int index)
            return index >= 0 && index < count ? index : throw new ArgumentException($"Mesh {index} does not exist; the file has {count}.");
        if (options.MeshName is string name)
        {
            IReadOnlyList<int> matches = file.IndicesNamed("meshes", name);
            return matches.Count == 1 ? matches[0] : throw new ArgumentException($"{matches.Count} meshes are named '{name}'.");
        }
        return count switch
        {
            1 => 0,
            0 => throw new InvalidDataException("The file has no meshes."),
            _ => throw new ArgumentException($"The file has {count} meshes ({string.Join(", ", Enumerable.Range(0, count).Select(candidate => $"{candidate}: '{NameOf(file.Item("meshes", candidate))}'"))}); choose one by index or name."),
        };
    }

    private static int? ChosenSkin(GltfFile file, int chosen)
    {
        if (chosen == GltfMeshOptions.NoSkin)
            return null;
        int count = file.Count("skins");
        return chosen >= 0 && chosen < count ? chosen : throw new ArgumentException($"Skin {chosen} does not exist; the file has {count}.");
    }

    internal static string[] TargetNames(JsonElement mesh) =>
        mesh.TryGetProperty("extras", out JsonElement extras) && extras.ValueKind == JsonValueKind.Object && extras.TryGetProperty("targetNames", out JsonElement names)
            ? [.. names.EnumerateArray().Select(name => name.GetString() ?? "")]
            : [];

    internal static string NameOf(JsonElement element) => element.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? "" : "";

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
        Count(file.Count("nodes") - file.PlacementOf(meshIndex).BareHolders, "node with its transform", "nodes with their transforms");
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

    private sealed class MeshBuilder(GltfFile file, JsonElement mesh, int? skin, LossLedger ledger, GltfMeshOptions options)
    {
        private const int ScanStride = 1 << 16;

        private readonly List<Float3> positions = [];
        private readonly List<Float3?> normals = [];
        private readonly List<Float4?> tangents = [];
        private readonly List<Color?> colors = [];
        private readonly List<List<Float2?>> uvChannels = [];
        private readonly List<List<(long Joint, float Weight)>> influences = [];
        private readonly List<Submesh> submeshes = [];
        private readonly List<TargetData> targets = [];
        private readonly Dictionary<string, int> sharedVertexBase = [];
        private bool anyJoints;
        // Set from what the attributes declare, as a vertex set may have no vertex left to show it.
        private bool anyNormals, anyTangents, anyColors;
        // The vertices of the set being read that are used, or null for all of them.
        private int[]? picked;
        private readonly Dictionary<string, int[]?> pickedByKey = [];
        private ILookup<string, JsonElement>? primitivesByKey;
        private readonly Dictionary<int, uint[]> indexReads = [];
        // Start is the first vertex number with nothing left out.
        private readonly List<(int Start, int Count, (int Joints, int Weights)[] Sets)> skinned = [];
        private int fullVertexCount;

        public int LeftOut { get; private set; }

        private sealed class TargetData
        {
            public List<Float3> Positions { get; } = [];
            public List<Float3?> Normals { get; } = [];
            public List<Float3?> Tangents { get; } = [];
            public bool HasNormals { get; set; }
            public bool HasTangents { get; set; }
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
                picked = options.LeaveOutUnusedVertices ? UsedBy(vertexKey, file.AccessorCount(attributes.GetProperty("POSITION").GetInt32())) : null;
                pickedByKey[vertexKey] = picked;
                AddVertices(attributes);
                AddTargets(primitive, vertexBase);
            }
            int vertexCount = file.AccessorCount(attributes.GetProperty("POSITION").GetInt32());
            uint[] indices = primitive.TryGetProperty("indices", out JsonElement indexAccessor)
                ? Indices(indexAccessor.GetInt32())
                : [.. Enumerable.Range(0, vertexCount).Select(index => (uint)index)];
            if (indices.Any(index => index >= vertexCount))
                throw new InvalidDataException($"A primitive index is outside its {vertexCount} vertices.");
            if (pickedByKey[vertexKey] is int[] kept)
                indices = [.. indices.Select(index => (uint)Array.BinarySearch(kept, (int)index))];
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

        private uint[] Indices(int accessor)
        {
            if (!options.LeaveOutUnusedVertices)
                return file.ReadUnsigned(accessor);
            if (!indexReads.TryGetValue(accessor, out uint[]? indices))
                indexReads[accessor] = indices = file.ReadUnsigned(accessor);
            return indices;
        }

        // Every primitive sharing the vertices counts, lines too, though MeshX leaves lines out.
        private int[]? UsedBy(string vertexKey, int vertexCount)
        {
            var used = new List<int>();
            primitivesByKey ??= mesh.GetProperty("primitives").EnumerateArray()
                .Where(primitive => primitive.TryGetProperty("attributes", out _))
                .ToLookup(VertexKey);
            foreach (JsonElement primitive in primitivesByKey[vertexKey])
            {
                int mode = primitive.TryGetProperty("mode", out JsonElement named) ? named.GetInt32() : TrianglesMode;
                if (!primitive.TryGetProperty("indices", out JsonElement accessor))
                    return null;
                try
                {
                    used.AddRange(Indices(accessor.GetInt32()).Where(index => index < vertexCount).Select(index => (int)index));
                }
                catch (InvalidDataException) when (mode is not (PointsMode or TrianglesMode or StripMode or FanMode))
                {
                    // A line primitive's indices were never read before, so damage in them refuses nothing.
                }
            }
            used.Sort();
            int distinct = 0;
            for (int entry = 0; entry < used.Count; entry++)
                if (distinct == 0 || used[distinct - 1] != used[entry])
                    used[distinct++] = used[entry];
            return distinct == vertexCount ? null : [.. used.Take(distinct)];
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
            List<(int Joints, int Weights)> skinAccessors = [];
            for (int set = 0; attributes.TryGetProperty($"JOINTS_{set}", out JsonElement joints) && attributes.TryGetProperty($"WEIGHTS_{set}", out JsonElement weights); set++)
            {
                RequireShape(joints.GetInt32(), $"JOINTS_{set}", count, SlotCount);
                skinSets.Add((file.ReadUnsigned(joints.GetInt32(), picked), Read(attributes, $"WEIGHTS_{set}", count, SlotCount)!));
                skinAccessors.Add((joints.GetInt32(), weights.GetInt32()));
            }
            CountUnsupportedAttributes(attributes, texcoords.Count, skinSets.Count, count);
            if (skinSets.Count > 0 && skin is null)
            {
                ledger.Add(UnskinnedJoints);
                skinSets.Clear();
                skinAccessors.Clear();
            }
            anyJoints |= skinSets.Count > 0;
            anyNormals |= normal is not null && count > 0;
            anyTangents |= tangent is not null && count > 0;
            anyColors |= color is not null && count > 0;
            int rows = picked?.Length ?? count;
            LeftOut += count - rows;
            if (options.LeaveOutUnusedVertices && skinAccessors.Count > 0)
            {
                skinned.Add((fullVertexCount, count, [.. skinAccessors]));
                RequireFiniteWeights([.. skinAccessors], count);
            }
            fullVertexCount += count;
            while (uvChannels.Count < texcoords.Count)
                uvChannels.Add([.. Enumerable.Repeat<Float2?>(null, positions.Count)]);

            for (int vertex = 0; vertex < rows; vertex++)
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

        // Each attribute is read per vertex, so a shorter or wider accessor is refused rather than read past.
        private float[]? Read(JsonElement attributes, string name, int vertexCount, params int[] components)
        {
            if (!attributes.TryGetProperty(name, out JsonElement accessor))
                return null;
            RequireShape(accessor.GetInt32(), name, vertexCount, components);
            return file.ReadFloats(accessor.GetInt32(), picked);
        }

        private SkinSetValues ValuesOf((int Joints, int Weights) set, int count) => file.SkinSets.GetOrAdd(set, _ =>
        {
            long highest = -1;
            int notFinite = -1;
            float notFiniteWeight = 0;
            bool huge = false;
            foreach (int[] elements in Stretches(count))
            {
                uint[] joints = file.ReadUnsigned(set.Joints, elements);
                float[] weights = file.ReadFloats(set.Weights, elements);
                for (int slot = 0; slot < weights.Length; slot++)
                {
                    float weight = weights[slot];
                    if (!float.IsFinite(weight))
                    {
                        if (notFinite < 0)
                            (notFinite, notFiniteWeight) = (elements[slot / SlotCount], weight);
                    }
                    else if (weight > 0f)
                    {
                        highest = Math.Max(highest, joints[slot]);
                        huge |= weight > float.MaxValue / 16;
                    }
                }
            }
            return new SkinSetValues(highest, notFinite, notFiniteWeight, huge);
        });

        private static IEnumerable<int[]> Stretches(int count)
        {
            for (int start = 0; start < count; start += ScanStride)
                yield return [.. Enumerable.Range(start, Math.Min(ScanStride, count - start))];
        }

        private void RequireFiniteWeights((int Joints, int Weights)[] sets, int count)
        {
            SkinSetValues? first = sets.Select(set => ValuesOf(set, count)).Where(values => values.FirstNotFinite >= 0).MinBy(values => values.FirstNotFinite);
            if (first is not null)
                throw new InvalidDataException($"Vertex {first.FirstNotFinite} has a weight of {first.NotFiniteWeight}; weights must be finite.");
        }

        // Refuses in vertex order what a vertex left out would have been refused for.
        private void RequireBindable(int jointCount)
        {
            bool renormalize = options.InfluenceTrim == BoneInfluenceTrim.Renormalize;
            foreach ((int start, int count, (int Joints, int Weights)[] sets) in skinned)
            {
                if (!sets.Select(set => ValuesOf(set, count)).Any(values => values.HighestJoint >= jointCount || (renormalize && values.HugeWeight)))
                    continue;
                foreach (int[] elements in Stretches(count))
                {
                    List<(uint[], float[])> read = [.. sets.Select(set => (file.ReadUnsigned(set.Joints, elements), file.ReadFloats(set.Weights, elements)))];
                    for (int row = 0; row < elements.Length; row++)
                    {
                        List<(long Joint, float Weight)> found = Influences(read, row);
                        RequireJoints(found, start + elements[row], jointCount);
                        if (renormalize && found.Count > SlotCount)
                            EngineImport.Binding([.. found.Select(influence => ((int)influence.Joint, influence.Weight))], normalize: true, start + elements[row]);
                    }
                }
            }
        }

        private static void RequireJoints(List<(long Joint, float Weight)> vertexInfluences, int vertex, int jointCount)
        {
            if (vertexInfluences.Any(influence => influence.Joint >= jointCount))
                throw new InvalidDataException($"Vertex {vertex} names joint {vertexInfluences.Max(influence => influence.Joint)}; the skin has {jointCount}.");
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

        // Assimp adds every positive influence in joint order, and BoneBinding.AddBone keeps four.
        private static List<(long Joint, float Weight)> Influences(List<(uint[] Joints, float[] Weights)> skinSets, int vertex)
        {
            var found = new List<(long Joint, float Weight)>();
            foreach ((uint[] joints, float[] weights) in skinSets)
                for (int slot = 0; slot < SlotCount; slot++)
                {
                    float weight = weights[vertex * SlotCount + slot];
                    if (!float.IsFinite(weight))
                        throw new InvalidDataException($"Vertex {vertex} has a weight of {weight}; weights must be finite.");
                    if (weight > 0f)
                        found.Add((joints[vertex * SlotCount + slot], weight));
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
                target.HasNormals |= normal is not null && count > 0;
                target.HasTangents |= tangent is not null && count > 0;
                for (int vertex = 0; vertex < (picked?.Length ?? count); vertex++)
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
            if (anyNormals)
                mesh.Normals = [.. normals.Select(normal => normal ?? default)];
            if (anyTangents)
                mesh.Tangents = [.. tangents.Select(tangent => tangent ?? default)];
            if (anyColors)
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

        // ModelImporter.ImportMesh appends "_" until the name is unique, as MeshX refuses a repeated name.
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
                mesh.Bones.Add(new Bone(BoneName(joints[joint]), inverseBindMatrices is null ? Float4x4.Identity : EngineImport.MirroredColumnMajor(inverseBindMatrices, joint)));

            RequireBindable(joints.Length);
            var bindings = new BoneBinding[positions.Count];
            for (int vertex = 0; vertex < positions.Count; vertex++)
            {
                RequireJoints(influences[vertex], vertex, joints.Length);
                List<(int Joint, float Weight)> vertexInfluences = [.. influences[vertex].Select(influence => ((int)influence.Joint, influence.Weight))];
                bool trimmed = vertexInfluences.Count > SlotCount;
                if (trimmed)
                    ledger.Add(BoneInfluencesOver4);
                bindings[vertex] = EngineImport.Binding(vertexInfluences, normalize: trimmed && options.InfluenceTrim == BoneInfluenceTrim.Renormalize, vertex);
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

        private BlendShape BlendShapeOf(TargetData target, string name, Mesh mesh)
        {
            while (target.Positions.Count < positions.Count)
            {
                target.Positions.Add(default);
                target.Normals.Add(null);
                target.Tangents.Add(null);
            }
            bool hasNormals = target.HasNormals;
            bool hasTangents = target.HasTangents;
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

        // Assimp stores the bitangent as cross(N, T) * w, and the engine mirrors all three and recovers w.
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

// The importer stores V as 1 - V, which loses some values because floats below 0.5 are finer.
internal static class UvFlip
{
    public static bool Reverses(float original, float flipped) => BitConverter.SingleToInt32Bits(1f - flipped) == BitConverter.SingleToInt32Bits(original);
}
