using Resonite.Assets.Meshes;
using Resonite.Assets.Values;

namespace Resonite.Assets.Conversion;

// What FrooxEngine.ModelImporter does to every imported mesh, shared by the converters that match it.
internal static class EngineImport
{
    public const int SlotCount = 4;

    // BoneBinding.AddBone, Sort and FillInEmpty(0), as ModelImporter.ImportMesh leaves every vertex. The engine also
    // normalizes every vertex and drops influences under 0.0001; here only a vertex that lost influences is rescaled.
    public static BoneBinding Binding(List<(int Joint, float Weight)> vertexInfluences, bool normalize)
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

    // glTF and FBX store matrices column by column; the engine's mirror is conjugation by diag(-1, 1, 1, 1), which negates
    // every element in row 0 or column 0 except the corner.
    public static Float4x4 MirroredColumnMajor(float[] columnMajor, int index)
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
}
