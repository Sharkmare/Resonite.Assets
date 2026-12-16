using System.Globalization;
using System.Text;
using Resonite.Assets.Binary;

namespace Resonite.Assets.Unity;

/// <summary>Names a Unity mesh's bones by matching its stored hashes against skeleton paths the caller supplies.</summary>
public static class UnityBonePaths
{
    public const char Separator = '/';
    public const int MaximumDepth = 256;

    /// <summary>Unity's hash of a transform path: the CRC-32 of its bytes, '/'-joined from the avatar root.</summary>
    public static uint HashPath(string path) => Crc32.Compute(Encoding.UTF8.GetBytes(path));

    public static IReadOnlyList<uint> BoneHashes(UnityMesh unityMesh)
    {
        string text = unityMesh.BoneNameHashes;
        if (text.Length % 8 != 0 || !text.All(Uri.IsHexDigit))
            throw new InvalidDataException($"Unity mesh '{unityMesh.Name}': m_BoneNameHashes is not a whole number of 32 bit hex values.");
        var hashes = new uint[text.Length / 8];
        for (int at = 0; at < hashes.Length; at++)
        {
            hashes[at] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(Convert.FromHexString(text.AsSpan(at * 8, 8)));
        }
        return hashes;
    }

    /// <summary>Every path a chain of names gives from some ancestor down, since the avatar root is not known.</summary>
    public static IEnumerable<string> SuffixPaths(IReadOnlyList<string> chain) =>
        Enumerable.Range(0, chain.Count).Select(start => string.Join(Separator, chain.Skip(start)));

    /// <summary>The paths of a model's skeleton transforms, from every ancestor down.</summary>
    public static IEnumerable<string> SkeletonPaths(UnityHumanDescription description)
    {
        Dictionary<string, UnityHumanSkeletonBone> byName = [];
        foreach (UnityHumanSkeletonBone bone in description.Skeleton)
            byName.TryAdd(bone.Name, bone);
        foreach (UnityHumanSkeletonBone bone in description.Skeleton)
        {
            List<string> chain = [bone.Name];
            UnityHumanSkeletonBone current = bone;
            while (current.ParentName is not null && byName.TryGetValue(current.ParentName, out UnityHumanSkeletonBone? parent) && chain.Count < MaximumDepth)
            {
                current = parent;
                chain.Add(current.Name);
            }
            chain.Reverse();
            foreach (string path in SuffixPaths(chain))
                yield return path;
        }
    }

    /// <summary>The paths of a prefab or scene's objects, from every ancestor down.</summary>
    public static IEnumerable<string> ScenePaths(UnitySceneGraph graph)
    {
        foreach (UnitySceneObject sceneObject in graph.Objects.Values)
        {
            List<string> chain = [sceneObject.Name];
            UnitySceneObject current = sceneObject;
            while (current.Parent is long parentAddress && graph.Objects.TryGetValue(parentAddress, out UnitySceneObject? parent) && chain.Count < MaximumDepth)
            {
                current = parent;
                chain.Add(current.Name);
            }
            chain.Reverse();
            foreach (string path in SuffixPaths(chain))
                yield return path;
        }
    }

    /// <summary>The path of each bind pose, null where none hashes to it, refusing a shared hash.</summary>
    public static IReadOnlyList<string?> Resolve(UnityMesh unityMesh, IEnumerable<string> candidatePaths)
    {
        Dictionary<uint, string?> byHash = [];
        foreach (string path in candidatePaths)
        {
            uint hash = HashPath(path);
            if (byHash.TryGetValue(hash, out string? known))
            {
                if (known != path)
                    byHash[hash] = null;
            }
            else
                byHash[hash] = path;
        }
        List<string?> resolved = [];
        IReadOnlyList<uint> hashes = BoneHashes(unityMesh);
        for (int index = 0; index < hashes.Count; index++)
        {
            if (byHash.TryGetValue(hashes[index], out string? path))
                resolved.Add(path ?? throw new InvalidDataException($"Unity mesh '{unityMesh.Name}': bone {index} hash {hashes[index].ToString(CultureInfo.InvariantCulture)} matches more than one candidate path."));
            else
                resolved.Add(null);
        }
        return resolved;
    }

    /// <summary>The name of each bone, the last element of its resolved path, refusing a bone no candidate resolves.</summary>
    public static IReadOnlyList<string> BoneNames(UnityMesh unityMesh, IEnumerable<string> candidatePaths)
    {
        IReadOnlyList<string?> resolved = Resolve(unityMesh, candidatePaths);
        int missing = resolved.Count(path => path is null);
        if (missing > 0)
            throw new InvalidDataException($"Unity mesh '{unityMesh.Name}': no candidate path hashes to {missing} of {resolved.Count} bones, the first being bone {resolved.ToList().FindIndex(path => path is null)}.");
        return [.. resolved.Select(path => path![(path!.LastIndexOf(Separator) + 1)..])];
    }
}
