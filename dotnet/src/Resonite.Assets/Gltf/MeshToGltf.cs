using System.Buffers.Binary;
using System.Text;
using System.Globalization;
using System.Text.Json;
using Resonite.Assets.Conversion;
using Resonite.Assets.Meshes;
using Resonite.Assets.Values;

namespace Resonite.Assets.Gltf;

public sealed class MeshGltfOptions
{
    public IReadOnlyCollection<string> AllowedLosses { get; init; } = [];
    public string MeshName { get; init; } = "Mesh";
    /// Linear, as glTF defines COLOR_0, or sRGB, which comes out right through the import's second conversion.
    public ColorProfile VertexColourProfile { get; init; } = ColorProfile.Linear;
    /// Gives a joint whose bind pose mirrors the frame J times diag(-1, 1, 1), so the import places it right (negative-scale-node).
    public bool BakeJointMirrors { get; init; } = true;
}

public sealed record MeshGltfConversion(byte[] Glb, IReadOnlyList<ConversionLoss> Losses);

// The inverse of GltfToMesh, so a MeshX written to .glb and read back is the same mesh, but for the bind pose of a baked joint mirror.
public static class MeshToGltf
{
    public const string UvChannels3D4D = "uv-channels-3d-4d";
    public const string EmptyUvChannels = "empty-uv-channels";
    public const string BlendShapeFrames = "blendshape-frames";
    public const string ColourProfileRounding = "colour-profile-rounding";
    public const string EmptySubmeshSlots = "empty-submesh-slots";
    public const string UvFlipRounding = "uv-flip-rounding";

    public static IReadOnlyList<string> LossNames { get; } = [BlendShapeFrames, ColourProfileRounding, EmptySubmeshSlots, EmptyUvChannels, UvChannels3D4D, UvFlipRounding];

    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunk = 0x4E4F534A;
    private const uint BinaryChunk = 0x004E4942;
    private const int ArrayBufferTarget = 34962;
    private const int ElementArrayBufferTarget = 34963;
    private const int MaxJointsInUnsignedShort = 65536;

    public static MeshGltfConversion Convert(Mesh mesh, MeshGltfOptions? options = null)
    {
        options ??= new MeshGltfOptions();
        if (options.VertexColourProfile is not (ColorProfile.Linear or ColorProfile.sRGB))
            throw new ArgumentException($"Vertex colours are stored as Linear or sRGB, not {options.VertexColourProfile}.", nameof(options));
        mesh.Validate();
        var ledger = new LossLedger(LossNames, options.AllowedLosses);
        var writer = new GlbWriter();
        var attributes = new Dictionary<string, int>();
        int vertexCount = mesh.VertexCount;

        attributes["POSITION"] = writer.Floats([.. mesh.Positions.SelectMany(position => Mirror(position))], "VEC3", withBounds: true);
        if (mesh.Normals is Float3[] normals)
            attributes["NORMAL"] = writer.Floats([.. normals.SelectMany(normal => Mirror(normal))], "VEC3");
        if (mesh.Tangents is Float4[] tangents)
            attributes["TANGENT"] = writer.Floats([.. tangents.SelectMany(tangent => new[] { -tangent.X, tangent.Y, tangent.Z, tangent.W })], "VEC4");
        AddUvChannels(mesh, writer, attributes, ledger);
        if (mesh.Colors is Color[] colors)
            attributes["COLOR_0"] = writer.Floats([.. colors.SelectMany(color => GltfColour(color, mesh.ColorProfile, options.VertexColourProfile))], "VEC4");
        if (mesh.Colors is not null && mesh.ColorProfile != options.VertexColourProfile)
            ledger.Add(ColourProfileRounding, vertexCount);
        if (mesh.BoneBindings is BoneBinding[] bindings && mesh.Bones.Count > 0)
        {
            if (mesh.Bones.Count > MaxJointsInUnsignedShort)
                throw new InvalidDataException($"{mesh.Bones.Count} bones; glTF joint indices stop at {MaxJointsInUnsignedShort}.");
            attributes["JOINTS_0"] = writer.UnsignedShorts([.. bindings.SelectMany(binding => new[] { binding.BoneIndex0, binding.BoneIndex1, binding.BoneIndex2, binding.BoneIndex3 }).Select(bone => (ushort)Math.Max(bone, 0))]);
            attributes["WEIGHTS_0"] = writer.Floats([.. bindings.SelectMany(binding => new[] { binding.Weight0, binding.Weight1, binding.Weight2, binding.Weight3 })], "VEC4");
        }
        List<Dictionary<string, int>> targets = AddTargets(mesh, writer, ledger);

        var primitives = new List<(int Mode, int Indices)>();
        foreach (Submesh? submesh in mesh.Submeshes)
        {
            if (submesh is null)
            {
                ledger.Add(EmptySubmeshSlots);
                continue;
            }
            primitives.Add(submesh.Topology == SubmeshTopology.Points
                ? (0, writer.Indices(submesh.Indices))
                : (4, writer.Indices(GltfTriangles(submesh.Indices))));
        }
        IReadOnlyList<ConversionLoss> losses = ledger.RequireAllowed();
        return new MeshGltfConversion(writer.Finish(mesh, options.MeshName, attributes, targets, primitives, options.BakeJointMirrors), losses);
    }

    public static IReadOnlyList<ConversionLoss> Write(string path, Mesh mesh, MeshGltfOptions? options = null)
    {
        MeshGltfConversion conversion = Convert(mesh, options);
        File.WriteAllBytes(path, conversion.Glb);
        return conversion.Losses;
    }

    private static void AddUvChannels(Mesh mesh, GlbWriter writer, Dictionary<string, int> attributes, LossLedger ledger)
    {
        int lastStored = mesh.UvChannels.FindLastIndex(channel => channel.StoresData);
        for (int index = 0; index < mesh.UvChannels.Count; index++)
        {
            UvChannel channel = mesh.UvChannels[index];
            if (!channel.StoresData)
            {
                ledger.Add(EmptyUvChannels);
                if (index < lastStored)
                    attributes[$"TEXCOORD_{index}"] = writer.Floats(new float[mesh.VertexCount * 2], "VEC2");
                continue;
            }
            if (channel.Dimension > 2)
                ledger.Add(UvChannels3D4D);
            var values = new float[mesh.VertexCount * 2];
            for (int vertex = 0; vertex < mesh.VertexCount; vertex++)
            {
                values[vertex * 2] = channel.Values[vertex * channel.Dimension];
                float v = channel.Values[vertex * channel.Dimension + 1];
                values[vertex * 2 + 1] = 1f - v;
                if (!UvFlip.Reverses(v, values[vertex * 2 + 1]))
                    ledger.Add(UvFlipRounding);
            }
            attributes[$"TEXCOORD_{index}"] = writer.Floats(values, "VEC2");
        }
    }

    private static List<Dictionary<string, int>> AddTargets(Mesh mesh, GlbWriter writer, LossLedger ledger)
    {
        var targets = new List<Dictionary<string, int>>();
        foreach (BlendShape shape in mesh.BlendShapes)
        {
            if (shape.Frames.Count != 1 || shape.Frames[0].Weight != 1f)
                ledger.Add(BlendShapeFrames);
            var target = new Dictionary<string, int>();
            if (shape.Frames.Count > 0)
            {
                BlendShapeFrame frame = shape.Frames[^1];
                target["POSITION"] = writer.Floats([.. frame.DensePositions(mesh.VertexCount).SelectMany(delta => Mirror(delta))], "VEC3", withBounds: true);
                if (frame.DenseNormals(mesh.VertexCount) is Float3[] normals)
                    target["NORMAL"] = writer.Floats([.. normals.SelectMany(delta => Mirror(delta))], "VEC3");
                if (frame.DenseTangents(mesh.VertexCount) is Float3[] tangents)
                    target["TANGENT"] = writer.Floats([.. tangents.SelectMany(delta => Mirror(delta))], "VEC3");
            }
            else
                target["POSITION"] = writer.Floats(new float[mesh.VertexCount * 3], "VEC3", withBounds: true);
            targets.Add(target);
        }
        return targets;
    }

    private static float[] Mirror(Float3 value) => [-value.X, value.Y, value.Z];

    // GltfToMesh reverses (a, b, c) to (c, b, a); reversing again restores the file's order.
    private static int[] GltfTriangles(int[] indices)
    {
        var reversed = new int[indices.Length];
        for (int corner = 0; corner < indices.Length; corner += 3)
        {
            reversed[corner] = indices[corner + 2];
            reversed[corner + 1] = indices[corner + 1];
            reversed[corner + 2] = indices[corner];
        }
        return reversed;
    }

    // Converted with the engine's own ColorProfileHelper.ConvertProfile and ToLinear.
    private static float[] GltfColour(Color color, ColorProfile profile, ColorProfile fileProfile) => (fileProfile, profile) switch
    {
        (_, _) when profile == fileProfile => [color.R, color.G, color.B, color.A],
        (ColorProfile.sRGB, ColorProfile.Linear) => [LinearToSrgb(color.R), LinearToSrgb(color.G), LinearToSrgb(color.B), color.A],
        (ColorProfile.sRGB, ColorProfile.sRGBAlpha) => [color.R, color.G, color.B, LinearToSrgb(SrgbToLinear(color.A))],
        (ColorProfile.Linear, ColorProfile.sRGB) => [SrgbToLinear(color.R), SrgbToLinear(color.G), SrgbToLinear(color.B), color.A],
        (ColorProfile.Linear, ColorProfile.sRGBAlpha) => [SrgbToLinear(color.R), SrgbToLinear(color.G), SrgbToLinear(color.B), SrgbToLinear(color.A)],
        _ => throw new NotSupportedException($"Colour profile {profile}."),
    };

    internal static float LinearToSrgb(float value)
    {
        float sign = 1f;
        if (value < 0f)
        {
            value = -value;
            sign = -1f;
        }
        if (value >= 1f)
            return value * sign;
        return (value <= 0.0031308f ? 12.92f * value : MathF.Pow(value, 5f / 12f) * 1.055f - 0.055f) * sign;
    }

    internal static float SrgbToLinear(float value)
    {
        float sign = 1f;
        if (value < 0f)
        {
            value = -value;
            sign = -1f;
        }
        return (value >= 1f ? value : value <= 0.04045f ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f)) * sign;
    }

    private sealed class GlbWriter
    {
        private readonly MemoryStream binary = new();
        private readonly List<string> bufferViews = [];
        private readonly List<string> accessors = [];

        public int Floats(float[] values, string type, bool withBounds = false)
        {
            int components = type switch { "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, _ => 1 };
            int view = View(values.Length * 4, ArrayBufferTarget, bytes =>
            {
                for (int index = 0; index < values.Length; index++)
                    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(index * 4), values[index]);
            });
            string bounds = "";
            if (withBounds && values.Length > 0)
            {
                float[] min = [.. Enumerable.Range(0, components).Select(component => Enumerable.Range(0, values.Length / components).Min(element => values[element * components + component]))];
                float[] max = [.. Enumerable.Range(0, components).Select(component => Enumerable.Range(0, values.Length / components).Max(element => values[element * components + component]))];
                bounds = $",\"min\":{Json.Floats(min)},\"max\":{Json.Floats(max)}";
            }
            return Accessor($"{{\"bufferView\":{view},\"componentType\":{GltfFile.ComponentType.Float},\"count\":{values.Length / components},\"type\":\"{type}\"{bounds}}}");
        }

        public int UnsignedShorts(ushort[] values)
        {
            int view = View(values.Length * 2, ArrayBufferTarget, bytes =>
            {
                for (int index = 0; index < values.Length; index++)
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index * 2), values[index]);
            });
            return Accessor($"{{\"bufferView\":{view},\"componentType\":{GltfFile.ComponentType.UnsignedShort},\"count\":{values.Length / 4},\"type\":\"VEC4\"}}");
        }

        public int Indices(int[] values)
        {
            int view = View(values.Length * 4, ElementArrayBufferTarget, bytes =>
            {
                for (int index = 0; index < values.Length; index++)
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index * 4), (uint)values[index]);
            });
            return Accessor($"{{\"bufferView\":{view},\"componentType\":{GltfFile.ComponentType.UnsignedInt},\"count\":{values.Length},\"type\":\"SCALAR\"}}");
        }

        public int InverseBindMatrices(IReadOnlyList<Bone> bones, bool bakeJointMirrors)
        {
            var values = new float[bones.Count * 16];
            for (int bone = 0; bone < bones.Count; bone++)
                ColumnMajor(WrittenInverseBind(bones[bone], bakeJointMirrors)).CopyTo(values, bone * 16);
            int view = View(values.Length * 4, 0, bytes =>
            {
                for (int index = 0; index < values.Length; index++)
                    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(index * 4), values[index]);
            });
            return Accessor($"{{\"bufferView\":{view},\"componentType\":{GltfFile.ComponentType.Float},\"count\":{bones.Count},\"type\":\"MAT4\"}}");
        }

        private int View(int length, int target, Action<byte[]> fill)
        {
            while (binary.Length % 4 != 0)
                binary.WriteByte(0);
            var bytes = new byte[length];
            fill(bytes);
            long offset = binary.Length;
            binary.Write(bytes);
            bufferViews.Add($"{{\"buffer\":0,\"byteOffset\":{offset},\"byteLength\":{length}{(target != 0 ? $",\"target\":{target}" : "")}}}");
            return bufferViews.Count - 1;
        }

        private int Accessor(string json)
        {
            accessors.Add(json);
            return accessors.Count - 1;
        }

        public byte[] Finish(Mesh mesh, string meshName, Dictionary<string, int> attributes, List<Dictionary<string, int>> targets, List<(int Mode, int Indices)> primitives,
            bool bakeJointMirrors)
        {
            int? inverseBindMatrices = mesh.BoneBindings is not null && mesh.Bones.Count > 0 ? InverseBindMatrices(mesh.Bones, bakeJointMirrors) : null;
            while (binary.Length % 4 != 0)
                binary.WriteByte(0);
            var nodes = new List<string>();
            if (inverseBindMatrices is not null)
                foreach (Bone bone in mesh.Bones)
                    nodes.Add($"{{\"name\":{Json.String(bone.Name)}{JointMatrix(bone, bakeJointMirrors)}}}");
            nodes.Add($"{{\"name\":{Json.String(meshName)},\"mesh\":0{(inverseBindMatrices is null ? "" : ",\"skin\":0")}}}");

            string attributeJson = Json.Object(attributes);
            string targetJson = targets.Count > 0 ? $",\"targets\":[{string.Join(",", targets.Select(Json.Object))}]" : "";
            string primitiveJson = string.Join(",", primitives.Select(primitive => $"{{\"attributes\":{attributeJson},\"indices\":{primitive.Indices},\"mode\":{primitive.Mode}{targetJson}}}"));
            string extras = targets.Count > 0 ? $",\"extras\":{{\"targetNames\":[{string.Join(",", mesh.BlendShapes.Select(shape => Json.String(shape.Name)))}]}}" : "";
            string skins = inverseBindMatrices is int matrices
                ? $",\"skins\":[{{\"inverseBindMatrices\":{matrices},\"joints\":{Json.Range(mesh.Bones.Count)}}}]"
                : "";
            string json = "{\"asset\":{\"version\":\"2.0\",\"generator\":\"Resonite.Assets\"}"
                + $",\"scene\":0,\"scenes\":[{{\"nodes\":{Json.Range(nodes.Count)}}}]"
                + $",\"nodes\":[{string.Join(",", nodes)}]"
                + $",\"meshes\":[{{\"name\":{Json.String(meshName)},\"primitives\":[{primitiveJson}]{extras}}}]"
                + skins
                + $",\"accessors\":[{string.Join(",", accessors)}]"
                + $",\"bufferViews\":[{string.Join(",", bufferViews)}]"
                + $",\"buffers\":[{{\"byteLength\":{binary.Length}}}]}}";
            return Container(Encoding.UTF8.GetBytes(json), binary.ToArray());
        }

        // A joint node sits where its bind pose puts it, so the file opens in bind pose; GltfToMesh reads only the matrices.
        private static string JointMatrix(Bone bone, bool bakeJointMirrors)
        {
            Float4x4? jointToMesh = Inverse(WrittenInverseBind(bone, bakeJointMirrors));
            return jointToMesh is Float4x4 matrix ? $",\"matrix\":{Json.Floats(ColumnMajor(matrix))}" : "";
        }

        private static byte[] Container(byte[] json, byte[] binaryChunk)
        {
            int jsonLength = (json.Length + 3) & ~3;
            int binaryLength = (binaryChunk.Length + 3) & ~3;
            int total = 12 + 8 + jsonLength + (binaryLength > 0 ? 8 + binaryLength : 0);
            var bytes = new byte[total];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, GlbMagic);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)total);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), (uint)jsonLength);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), JsonChunk);
            json.CopyTo(bytes, 20);
            bytes.AsSpan(20 + json.Length, jsonLength - json.Length).Fill((byte)' ');
            if (binaryLength > 0)
            {
                int start = 20 + jsonLength;
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(start), (uint)binaryLength);
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(start + 4), BinaryChunk);
                binaryChunk.CopyTo(bytes, start + 8);
            }
            return bytes;
        }
    }

    private static class Json
    {
        public static string String(string value) => "\"" + JsonEncodedText.Encode(value).ToString() + "\"";

        // "R" gives the shortest text that reads back as the same float. JSON has no NaN or infinity.
        public static string Floats(IEnumerable<float> values) => "[" + string.Join(",", values.Select(value => float.IsFinite(value)
            ? value.ToString("R", CultureInfo.InvariantCulture)
            : throw new InvalidDataException($"A glTF JSON number cannot be {value}."))) + "]";

        public static string Range(int count) => "[" + string.Join(",", Enumerable.Range(0, count)) + "]";

        public static string Object(Dictionary<string, int> entries) => "{" + string.Join(",", entries.Select(entry => $"{String(entry.Key)}:{entry.Value}")) + "}";
    }

    private static Float4x4 MirroredMatrix(Float4x4 matrix) => new(
        matrix.M00, -matrix.M01, -matrix.M02, -matrix.M03,
        -matrix.M10, matrix.M11, matrix.M12, matrix.M13,
        -matrix.M20, matrix.M21, matrix.M22, matrix.M23,
        -matrix.M30, matrix.M31, matrix.M32, matrix.M33);

    // Negating the joint's own X makes its frame J times diag(-1, 1, 1), which does not mirror, and leaves J times the inverse bind as it was.
    private static Float4x4 WrittenInverseBind(Bone bone, bool bakeJointMirrors)
    {
        Float4x4 inverseBind = MirroredMatrix(bone.BindPose);
        if (!bakeJointMirrors || Determinant3x3(inverseBind) >= 0)
            return inverseBind;
        return new Float4x4(
            -inverseBind.M00, -inverseBind.M01, -inverseBind.M02, -inverseBind.M03,
            inverseBind.M10, inverseBind.M11, inverseBind.M12, inverseBind.M13,
            inverseBind.M20, inverseBind.M21, inverseBind.M22, inverseBind.M23,
            inverseBind.M30, inverseBind.M31, inverseBind.M32, inverseBind.M33);
    }

    private static double Determinant3x3(Float4x4 matrix) =>
        (double)matrix.M00 * ((double)matrix.M11 * matrix.M22 - (double)matrix.M12 * matrix.M21)
        - (double)matrix.M01 * ((double)matrix.M10 * matrix.M22 - (double)matrix.M12 * matrix.M20)
        + (double)matrix.M02 * ((double)matrix.M10 * matrix.M21 - (double)matrix.M11 * matrix.M20);

    private static float[] ColumnMajor(Float4x4 matrix) =>
    [
        matrix.M00, matrix.M10, matrix.M20, matrix.M30,
        matrix.M01, matrix.M11, matrix.M21, matrix.M31,
        matrix.M02, matrix.M12, matrix.M22, matrix.M32,
        matrix.M03, matrix.M13, matrix.M23, matrix.M33,
    ];

    private static Float4x4? Inverse(Float4x4 matrix)
    {
        double[] m =
        [
            matrix.M00, matrix.M01, matrix.M02, matrix.M03,
            matrix.M10, matrix.M11, matrix.M12, matrix.M13,
            matrix.M20, matrix.M21, matrix.M22, matrix.M23,
            matrix.M30, matrix.M31, matrix.M32, matrix.M33,
        ];
        var inverse = new double[16];
        var augmented = new double[4, 8];
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
                augmented[row, column] = m[row * 4 + column];
            augmented[row, 4 + row] = 1;
        }
        for (int pivot = 0; pivot < 4; pivot++)
        {
            int best = pivot;
            for (int row = pivot + 1; row < 4; row++)
                if (Math.Abs(augmented[row, pivot]) > Math.Abs(augmented[best, pivot]))
                    best = row;
            if (Math.Abs(augmented[best, pivot]) < 1e-12)
                return null;
            for (int column = 0; column < 8; column++)
                (augmented[pivot, column], augmented[best, column]) = (augmented[best, column], augmented[pivot, column]);
            double scale = augmented[pivot, pivot];
            for (int column = 0; column < 8; column++)
                augmented[pivot, column] /= scale;
            for (int row = 0; row < 4; row++)
            {
                if (row == pivot)
                    continue;
                double factor = augmented[row, pivot];
                for (int column = 0; column < 8; column++)
                    augmented[row, column] -= factor * augmented[pivot, column];
            }
        }
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                inverse[row * 4 + column] = augmented[row, 4 + column];
        float At(int row, int column) => (float)inverse[row * 4 + column];
        return new Float4x4(
            At(0, 0), At(0, 1), At(0, 2), At(0, 3),
            At(1, 0), At(1, 1), At(1, 2), At(1, 3),
            At(2, 0), At(2, 1), At(2, 2), At(2, 3),
            At(3, 0), At(3, 1), At(3, 2), At(3, 3));
    }
}
