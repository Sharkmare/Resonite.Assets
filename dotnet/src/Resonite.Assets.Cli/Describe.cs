using Resonite.Assets.Animations;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Meshes;
using Resonite.Assets.Packages;
using Resonite.Assets.Values;

namespace Resonite.Assets.Cli;

internal static class Describe
{
    public static void File(string path, TextWriter output)
    {
        switch (AssetFiles.KindOf(AssetFiles.FormatOf(path)))
        {
            case AssetKind.Mesh:
                Mesh(MeshXFormat.Read(path), output);
                break;
            case AssetKind.Animation:
                Animation(AssetFiles.ReadAnimation(path), output);
                break;
            case AssetKind.DataTree:
                DataTree(AssetFiles.ReadDataTree(path), output);
                break;
            default:
                using (ResonitePackage package = ResonitePackage.Open(path))
                    Package(package, output);
                break;
        }
    }

    public static void Mesh(Mesh mesh, TextWriter output)
    {
        var attributes = new List<string> { "positions" };
        if (mesh.Normals is not null)
            attributes.Add("normals");
        if (mesh.Tangents is not null)
            attributes.Add("tangents");
        if (mesh.Colors is not null)
            attributes.Add("colors");
        if (mesh.BoneBindings is not null)
            attributes.Add("bone bindings");
        output.WriteLine($"mesh: {mesh.VertexCount} vertices, colour profile {mesh.ColorProfile}");
        output.WriteLine($"  attributes: {string.Join(", ", attributes)}");
        output.WriteLine($"  uv channels: {(mesh.UvChannels.Count == 0 ? "none" : string.Join(", ", mesh.UvChannels.Select(channel => channel.Dimension)))}");
        for (int index = 0; index < mesh.Submeshes.Count; index++)
        {
            Submesh? submesh = mesh.Submeshes[index];
            output.WriteLine(submesh is null
                ? $"  submesh {index}: empty"
                : $"  submesh {index}: {submesh.ElementCount} {submesh.Topology.ToString().ToLowerInvariant()}");
        }
        output.WriteLine($"  bones: {mesh.Bones.Count}");
        foreach (BlendShape shape in mesh.BlendShapes)
            output.WriteLine($"  blendshape {shape.Name}: {shape.Storage.ToString().ToLowerInvariant()}, {shape.Frames.Count} frames");
    }

    public static void Animation(Animation animation, TextWriter output)
    {
        string duration = animation.GlobalDuration == float.MaxValue ? "unset" : $"{animation.GlobalDuration}s";
        output.WriteLine($"animation '{animation.Name}': {animation.Tracks.Count} tracks, global duration {duration}");
        foreach (AnimationTrack track in animation.Tracks)
            output.WriteLine($"  {track.Kind.ToString().ToLowerInvariant()} {track.ElementType.EngineName()} {track.Node}.{track.Property}: {track.FrameCount} frames, {track.Duration}s");
    }

    public static void DataTree(DataTreeDictionary tree, TextWriter output)
    {
        var counts = new NodeCounts();
        counts.Add(tree, depth: 1);
        output.WriteLine($"data tree: {counts.Dictionaries} dictionaries, {counts.Lists} lists, {counts.Values} values, depth {counts.Depth}");
        output.WriteLine($"  top level: {string.Join(", ", tree.Children.Keys)}");
    }

    public static void Package(ResonitePackage package, TextWriter output)
    {
        output.WriteLine($"package: {package.RecordIds.Count} records, {package.AssetSignatures.Count} assets, {package.MetadataSignatures.Count} metadata, {package.VariantSignatures.Count} assets with variants");
        foreach (string recordId in package.RecordIds)
            output.WriteLine($"  record {recordId}: {package.ReadRecord(recordId)["name"]}");
        if (package.RecordIds.Contains(PackageLayout.MainRecordId))
        {
            output.WriteLine($"  main tree: asset {package.MainAssetSignature()}");
            DataTree(package.ReadMainTree(), output);
        }
    }

    private sealed class NodeCounts
    {
        public int Dictionaries { get; private set; }
        public int Lists { get; private set; }
        public int Values { get; private set; }
        public int Depth { get; private set; }

        public void Add(DataTreeNode node, int depth)
        {
            Depth = Math.Max(Depth, depth);
            switch (node)
            {
                case DataTreeDictionary dictionary:
                    Dictionaries++;
                    foreach (DataTreeNode child in dictionary.Children.Values)
                        Add(child, depth + 1);
                    break;
                case DataTreeList list:
                    Lists++;
                    foreach (DataTreeNode child in list.Children)
                        Add(child, depth + 1);
                    break;
                default:
                    Values++;
                    break;
            }
        }
    }
}
