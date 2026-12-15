using Resonite.Assets.Animations;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;
using Resonite.Assets.Values;

namespace Resonite.Assets.Benchmarks;

public static class BenchmarkInputs
{
    public const int MeshSide = 256;
    public const int AnimationTracks = 64;
    public const int KeysPerTrack = 1024;
    public const int TreeSlots = 4096;

    public static Mesh GridMesh(int side = MeshSide)
    {
        int vertexCount = side * side;
        float step = 1f / (side - 1);
        var positions = new Float3[vertexCount];
        var uvs = new float[vertexCount * 2];
        var bindings = new BoneBinding[vertexCount];
        var lift = new Float3[vertexCount];
        for (int row = 0; row < side; row++)
        {
            for (int column = 0; column < side; column++)
            {
                int vertex = row * side + column;
                float u = column * step, v = row * step;
                positions[vertex] = new Float3(u, 0f, v);
                uvs[vertex * 2] = u;
                uvs[vertex * 2 + 1] = v;
                bindings[vertex] = new BoneBinding(vertex % 4, 0, 0, 0, 1f, 0f, 0f, 0f);
                lift[vertex] = new Float3(0f, u * v, 0f);
            }
        }

        var indices = new int[(side - 1) * (side - 1) * 6];
        int cursor = 0;
        for (int row = 0; row < side - 1; row++)
        {
            for (int column = 0; column < side - 1; column++)
            {
                int corner = row * side + column;
                indices[cursor++] = corner;
                indices[cursor++] = corner + side;
                indices[cursor++] = corner + 1;
                indices[cursor++] = corner + 1;
                indices[cursor++] = corner + side;
                indices[cursor++] = corner + side + 1;
            }
        }

        var mesh = new Mesh
        {
            Positions = positions,
            Normals = Enumerable.Repeat(new Float3(0f, 1f, 0f), vertexCount).ToArray(),
            Tangents = Enumerable.Repeat(new Float4(1f, 0f, 0f, 1f), vertexCount).ToArray(),
            BoneBindings = bindings,
        };
        mesh.UvChannels.Add(new UvChannel(2, uvs));
        mesh.Submeshes.Add(new Submesh(SubmeshTopology.Triangles, indices));
        for (int bone = 0; bone < 4; bone++)
            mesh.Bones.Add(new Bone($"Bone {bone}", Float4x4.Identity));
        var shape = new BlendShape("Lift");
        shape.Frames.Add(new BlendShapeFrame(1f) { PositionDeltas = lift });
        mesh.BlendShapes.Add(shape);
        return mesh;
    }

    public static Animation CurveAnimation(int tracks = AnimationTracks, int keysPerTrack = KeysPerTrack)
    {
        var animation = new Animation { Name = "Benchmark" };
        for (int track = 0; track < tracks; track++)
        {
            var curve = new CurveTrack<Float3> { Node = $"Node {track}", Property = "Position" };
            for (int key = 0; key < keysPerTrack; key++)
                curve.Insert(key / 30f, new Float3(track, key, track + key), KeyframeInterpolation.Linear);
            animation.Tracks.Add(curve);
        }
        return animation;
    }

    public static DataTreeDictionary SlotTree(int slots = TreeSlots)
    {
        var list = new DataTreeList();
        for (int slot = 0; slot < slots; slot++)
        {
            var position = new DataTreeList();
            position.Add(new DataTreeValue((double)slot));
            position.Add(new DataTreeValue(0.5));
            position.Add(new DataTreeValue(-slot / 2.0));
            var dictionary = new DataTreeDictionary();
            dictionary.Add("ID", new DataTreeValue($"ID{slot:X8}"));
            dictionary.Add("Name", new DataTreeValue($"Slot {slot}"));
            dictionary.Add("Persistent", new DataTreeValue(slot % 2 == 0));
            dictionary.Add("Order", new DataTreeValue((long)slot));
            dictionary.Add("Position", position);
            list.Add(dictionary);
        }
        var root = new DataTreeDictionary();
        root.Add("VersionNumber", new DataTreeValue("2026.12.15.39"));
        root.Add("Slots", list);
        return root;
    }
}
