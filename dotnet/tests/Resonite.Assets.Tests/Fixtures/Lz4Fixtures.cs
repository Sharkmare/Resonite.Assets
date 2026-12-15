using System.Text;
using Resonite.Assets.Compression;
using Resonite.Assets.Meshes;

namespace Resonite.Assets.Tests.Fixtures;

/// <summary>Buffers whose LZ4 chunks every language must write byte for byte; the engine tests hold them to LZ4Stream.</summary>
public static class Lz4Fixtures
{
    public const string Directory = "lz4";

    public static IReadOnlyList<(string Name, Func<byte[]> Build)> Buffers { get; } =
    [
        ("text", () => Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 4000)
            .Select(index => $"vertex {index} at {(index * 0.25).ToString(System.Globalization.CultureInfo.InvariantCulture)} weight {index % 7}\n")))),
        ("floats", () => [.. Enumerable.Range(0, 8000).SelectMany(index => BitConverter.GetBytes(MathF.Sin(index * 0.01f) * (index % 13)))]),
        ("noise", () => Noise(4096)),
        ("runs", () => [.. Enumerable.Range(0, 200_000).Select(index => (byte)(index / 300 % 5))]),
        ("triangle", () => MeshXFormat.ToArray(FixtureCatalog.Meshes["triangle"](), AssetEncoding.Plain)),
        ("two_chunks", () => [.. Enumerable.Range(0, (Lz4Chunks.ChunkBytes >> 2) + 1024)
            .SelectMany(index => BitConverter.GetBytes((float)Math.Round(MathF.Cos(index * 0.003f) * 100) / 4))]),
    ];

    public static IEnumerable<(string RelativePath, byte[] Bytes)> Generate()
    {
        foreach ((string name, Func<byte[]> build) in Buffers)
        {
            using var packed = new MemoryStream();
            Lz4Chunks.Compress(build(), packed);
            yield return ($"{name}.lz4", packed.ToArray());
        }
    }

    private static byte[] Noise(int length)
    {
        var bytes = new byte[length];
        uint state = 2463534242;
        for (int index = 0; index < length; index++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            bytes[index] = (byte)(state >> 24);
        }
        return bytes;
    }
}
