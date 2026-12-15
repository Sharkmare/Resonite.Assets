using System.Text.Json.Nodes;
using Resonite.Assets.Animations;
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;
using Resonite.Assets.Packages;
using Resonite.Assets.Values;

namespace Resonite.Assets.Tests.Fixtures;

// FixtureTests regenerates fixtures/ from this catalog when RESONITE_ASSETS_WRITE_FIXTURES=1 and otherwise checks it is current.
public static class FixtureCatalog
{
    public static IReadOnlyDictionary<string, Func<Mesh>> Meshes { get; } = new Dictionary<string, Func<Mesh>>
    {
        ["empty"] = () => new Mesh(),
        ["triangle"] = Triangle,
        ["full_static"] = FullStatic,
        ["skinned_blendshapes"] = SkinnedWithBlendShapes,
    };

    public static IReadOnlyDictionary<string, Func<Animation>> Animations { get; } = new Dictionary<string, Func<Animation>>
    {
        ["raw_all_types"] = () => EveryElementType(TrackKind.Raw),
        ["discrete_all_types"] = () => EveryElementType(TrackKind.Discrete),
        ["curve_all_types"] = () => EveryElementType(TrackKind.Curve),
        ["curve_interpolations"] = CurveInterpolations,
    };

    public static IReadOnlyDictionary<string, Func<DataTreeDictionary>> DataTrees { get; } = new Dictionary<string, Func<DataTreeDictionary>>
    {
        ["every_value_kind"] = EveryValueKind,
    };

    public static byte[] Package()
    {
        byte[] mesh = MeshXFormat.ToArray(Triangle(), AssetEncoding.Lz4);
        using var archive = new MemoryStream();
        using (var writer = new ResonitePackageWriter(archive))
        {
            string signature = writer.WriteAsset(mesh);
            writer.WriteMetadata(signature, "mesh", new JsonObject { ["vertexCount"] = 3 });
            writer.WriteVariant(signature, "lod1", mesh);
            writer.WriteMainObject(EveryValueKind(), "Fixture", new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc));
        }
        return archive.ToArray();
    }

    private static Mesh Triangle()
    {
        var mesh = new Mesh { Positions = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)] };
        mesh.Submeshes.Add(new Submesh(SubmeshTopology.Triangles, [0, 1, 2]));
        return mesh;
    }

    private static Mesh FullStatic()
    {
        const int vertexCount = 5;
        var mesh = new Mesh
        {
            Positions = Sequence(vertexCount, index => new Float3(index * 0.1f, -index * 2.5f, index * 1e-7f)),
            Normals = Sequence(vertexCount, index => new Float3(0, index % 2, 1 - index % 2)),
            Tangents = Sequence(vertexCount, index => new Float4(1, 0, 0, index % 2 == 0 ? 1 : -1)),
            Colors = Sequence(vertexCount, index => new Color(index / 4f, 0.5f, 1, 0.25f)),
            ColorProfile = ColorProfile.sRGBAlpha,
        };
        mesh.UvChannels.Add(new UvChannel(2, Sequence(vertexCount * 2, index => index * 0.125f)));
        mesh.UvChannels.Add(new UvChannel(3, Sequence(vertexCount * 3, index => -index * 0.5f)));
        mesh.UvChannels.Add(UvChannel.Empty);
        mesh.UvChannels.Add(new UvChannel(4, Sequence(vertexCount * 4, index => (float)index)));
        mesh.UvChannels.Add(UvChannel.Empty);
        mesh.Submeshes.Add(new Submesh(SubmeshTopology.Triangles, [0, 1, 2, 2, 3, 4]));
        mesh.Submeshes.Add(null);
        mesh.Submeshes.Add(new Submesh(SubmeshTopology.Points, [4, 0]));
        mesh.Submeshes.Add(new Submesh(SubmeshTopology.Triangles, []));
        return mesh;
    }

    private static Mesh SkinnedWithBlendShapes()
    {
        const int vertexCount = 6;
        var mesh = new Mesh
        {
            Positions = Sequence(vertexCount, index => new Float3(index, index * index, -index)),
            Normals = Sequence(vertexCount, _ => new Float3(0, 1, 0)),
            // Odd vertices leave their last two slots at -1, the engine's mark for an unused influence.
            BoneBindings = Sequence(vertexCount, index => index % 2 == 0
                ? new BoneBinding(0, 1, 0, 0, 0.75f, 0.25f, 0, 0)
                : new BoneBinding(1, 0, -1, -1, 0.75f, 0.25f, 0, 0)),
        };
        mesh.UvChannels.Add(new UvChannel(2, Sequence(vertexCount * 2, index => index / 12f)));
        mesh.Submeshes.Add(new Submesh(SubmeshTopology.Triangles, [0, 1, 2, 3, 4, 5]));
        mesh.Bones.Add(new Bone("Hips", Float4x4.Identity));
        mesh.Bones.Add(new Bone("Spine Ünïcode", Float4x4.Identity with { M03 = 0.5f, M13 = -1.25f }));

        var dense = new BlendShape("Smile") { HasNormals = true, HasTangents = true };
        foreach (float weight in new[] { 0.5f, 1f })
        {
            dense.Frames.Add(new BlendShapeFrame(weight)
            {
                PositionDeltas = Sequence(vertexCount, index => new Float3(weight * index, 0, 0)),
                NormalDeltas = Sequence(vertexCount, index => new Float3(0, weight, index)),
                TangentDeltas = Sequence(vertexCount, _ => new Float3(0, 0, -weight)),
            });
        }
        mesh.BlendShapes.Add(dense);

        var sparse = new BlendShape("Blink") { Storage = BlendShapeStorage.Sparse, HasNormals = true };
        sparse.Frames.Add(new BlendShapeFrame(1f)
        {
            PositionDeltas = [new(0, -0.1f, 0), new(0, -0.2f, 0), new(0.3f, 0, 0)],
            NormalDeltas = [new(0, 0, 1), new(0, 0, 1), new(1, 0, 0)],
            Ranges = [new SparseRange(0, 1, 2), new SparseRange(2, 5, 1)],
        });
        mesh.BlendShapes.Add(sparse);
        mesh.BlendShapes.Add(new BlendShape("No Frames"));
        return mesh;
    }

    private static Animation EveryElementType(TrackKind kind)
    {
        var animation = new Animation { Name = $"{kind} tracks", GlobalDuration = 2.5f };
        foreach (ElementType type in Enum.GetValues<ElementType>())
            animation.Tracks.Add(type.Visit(new SampleTrackBuilder(kind, type)));
        return animation;
    }

    private static Animation CurveInterpolations()
    {
        var animation = new Animation { Name = "Curve interpolations" };
        var shared = new CurveTrack<float> { Node = "Shared", Property = "Value", SharedInterpolation = KeyframeInterpolation.Linear };
        shared.Keyframes.AddRange([new(0, 0), new(1, 1), new(2, 0.5f)]);
        var mixed = new CurveTrack<Float3> { Node = "Mixed", Property = "Position" };
        mixed.Insert(0, new Float3(0, 0, 0), KeyframeInterpolation.Linear);
        mixed.Insert(1, new Float3(1, 2, 3), KeyframeInterpolation.Tangent, new Float3(0.1f, 0, 0), new Float3(0, 0.2f, 0));
        mixed.Insert(0.5f, new Float3(-1, 0, 1), KeyframeInterpolation.Hold);
        mixed.Insert(1, new Float3(4, 5, 6), KeyframeInterpolation.CubicBezier, new Float3(1, 1, 1), new Float3(-1, -1, -1));
        var rotation = new CurveTrack<FloatQ> { Node = "Mixed", Property = "Rotation" };
        rotation.Insert(0, FloatQ.Identity, KeyframeInterpolation.Linear);
        rotation.Insert(3, new FloatQ(0, 0.70710677f, 0, 0.70710677f), KeyframeInterpolation.Linear);
        animation.Tracks.AddRange([shared, mixed, rotation]);
        return animation;
    }

    private static DataTreeDictionary EveryValueKind()
    {
        var root = new DataTreeDictionary();
        root.Add("VersionNumber", new DataTreeValue("2026.12.15.1000"));
        root.Add("Int64", new DataTreeValue(1L << 40));
        root.Add("Int32", new DataTreeValue(-7));
        root.Add("Double", new DataTreeValue(0.1));
        root.Add("WholeDouble", new DataTreeValue(3.0));
        root.Add("True", new DataTreeValue(true));
        root.Add("Null", DataTreeValue.Null);
        root.Add("Date", new DataTreeValue(new DateTime(2026, 6, 24, 17, 26, 6, 326, DateTimeKind.Utc)));
        root.Add("Unicode", new DataTreeValue("Schlüssel 鍵 🔑"));
        var list = new DataTreeList();
        list.Add(new DataTreeValue(1L));
        list.Add(new DataTreeValue("two"));
        var nested = new DataTreeDictionary();
        nested.Add("ID", new DataTreeValue("IDB9A700"));
        nested.Add("Data", new DataTreeList());
        list.Add(nested);
        root.Add("List", list);
        root.Add("Empty", new DataTreeDictionary());
        return root;
    }

    private static T[] Sequence<T>(int count, Func<int, T> at) => [.. Enumerable.Range(0, count).Select(at)];

    private sealed class SampleTrackBuilder(TrackKind kind, ElementType type) : IElementVisitor<AnimationTrack>
    {
        public AnimationTrack Visit<T>()
        {
            T[] values = [SampleValues.Of<T>(1), SampleValues.Of<T>(2), SampleValues.Of<T>(3)];
            string node = $"{type.EngineName()} Node";
            switch (kind)
            {
                case TrackKind.Raw:
                    var raw = new RawTrack<T> { Node = node, Property = "Value", Interval = 0.25f };
                    raw.Frames.AddRange(values);
                    return raw;
                case TrackKind.Discrete:
                    var discrete = new DiscreteTrack<T> { Node = node, Property = "Value" };
                    for (int index = 0; index < values.Length; index++)
                        discrete.Keyframes.Add(new Keyframe<T>(index * 0.5f, values[index]));
                    return discrete;
                default:
                    var curve = new CurveTrack<T> { Node = node, Property = "Value" };
                    // The first keyframe needs tangents so every keyframe keeps the ones it is given; a tangent filled in by default is a null string, which neither this writer nor the engine can store.
                    curve.Insert(0, values[0], KeyframeInterpolation.Tangent, values[1], values[2]);
                    curve.Insert(1, values[1], KeyframeInterpolation.Linear, values[2], values[0]);
                    curve.Insert(2, values[2], KeyframeInterpolation.Hold, values[0], values[1]);
                    return curve;
            }
        }
    }
}

public static class SampleValues
{
    public static T Of<T>(int seed)
    {
        float scalar = seed * 0.75f - 1.5f;
        object value = typeof(T) switch
        {
            var t when t == typeof(bool) => seed % 2 == 1,
            var t when t == typeof(byte) => (byte)(seed * 40),
            var t when t == typeof(ushort) => (ushort)(seed * 1000),
            var t when t == typeof(uint) => (uint)seed * 100000u,
            var t when t == typeof(ulong) => (ulong)seed << 40,
            var t when t == typeof(sbyte) => (sbyte)(-seed * 20),
            var t when t == typeof(short) => (short)(-seed * 1000),
            var t when t == typeof(int) => -seed * 100000,
            var t when t == typeof(long) => -(long)seed << 40,
            var t when t == typeof(float) => scalar,
            var t when t == typeof(double) => seed / 3.0,
            var t when t == typeof(string) => $"Value {seed} ✓",
            var t when t == typeof(Bool2) => new Bool2(seed % 2 == 1, seed % 3 == 0),
            var t when t == typeof(Bool3) => new Bool3(seed % 2 == 1, seed % 3 == 0, true),
            var t when t == typeof(Bool4) => new Bool4(seed % 2 == 1, seed % 3 == 0, false, true),
            var t when t == typeof(Int2) => new Int2(seed, -seed),
            var t when t == typeof(Int3) => new Int3(seed, -seed, seed * 7),
            var t when t == typeof(Int4) => new Int4(seed, -seed, seed * 7, int.MinValue + seed),
            var t when t == typeof(UInt2) => new UInt2((uint)seed, uint.MaxValue - (uint)seed),
            var t when t == typeof(UInt3) => new UInt3((uint)seed, 2, 3),
            var t when t == typeof(UInt4) => new UInt4((uint)seed, 2, 3, 4),
            var t when t == typeof(Long2) => new Long2(seed, long.MaxValue - seed),
            var t when t == typeof(Long3) => new Long3(seed, -2, 3),
            var t when t == typeof(Long4) => new Long4(seed, -2, 3, -4),
            var t when t == typeof(Float2) => new Float2(scalar, -scalar),
            var t when t == typeof(Float3) => new Float3(scalar, 0.1f, -scalar),
            var t when t == typeof(Float4) => new Float4(scalar, 0.1f, -scalar, 1e-6f),
            var t when t == typeof(FloatQ) => new FloatQ(0, scalar / 4, 0, 1),
            var t when t == typeof(Float2x2) => new Float2x2(scalar, 1, 2, 3),
            var t when t == typeof(Float3x3) => new Float3x3(scalar, 1, 2, 3, 4, 5, 6, 7, 8),
            var t when t == typeof(Float4x4) => Float4x4.Identity with { M03 = scalar, M32 = -scalar },
            var t when t == typeof(Double2) => new Double2(seed / 3.0, -seed),
            var t when t == typeof(Double3) => new Double3(seed / 3.0, -seed, 0.1),
            var t when t == typeof(Double4) => new Double4(seed / 3.0, -seed, 0.1, 1e-12),
            var t when t == typeof(DoubleQ) => new DoubleQ(0, 0, seed / 9.0, 1),
            var t when t == typeof(Double2x2) => new Double2x2(seed / 3.0, 1, 2, 3),
            var t when t == typeof(Double3x3) => new Double3x3(seed / 3.0, 1, 2, 3, 4, 5, 6, 7, 8),
            var t when t == typeof(Double4x4) => new Double4x4(seed / 3.0, 0, 0, 1, 0, 1, 0, 2, 0, 0, 1, 3, 0, 0, 0, 1),
            var t when t == typeof(Color) => new Color(scalar, 0.5f, 0.25f, 1),
            var t when t == typeof(Color32) => new Color32((byte)(seed * 50), 128, 64, 255),
            _ => throw new NotSupportedException(typeof(T).Name),
        };
        return (T)value;
    }
}
