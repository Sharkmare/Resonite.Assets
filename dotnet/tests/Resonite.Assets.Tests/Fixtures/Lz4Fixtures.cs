using System.Text;
using Resonite.Assets.Compression;
using Resonite.Assets.Meshes;

namespace Resonite.Assets.Tests.Fixtures;

/// <summary>LZ4 chunks every language must write byte for byte, held to LZ4Stream by the engine tests.</summary>
public static class Lz4Fixtures
{
    public const string Directory = "lz4";

    public static IReadOnlyList<(string Name, Func<byte[]> Build)> Buffers { get; } =
    [
        ("text", () => Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 4000)
            .Select(index => $"vertex {index} at {(index * 0.25).ToString(System.Globalization.CultureInfo.InvariantCulture)} weight {index % 7}\n")))),
        ("floats", () => [.. Enumerable.Range(0, 8000)
            .SelectMany(index => BitConverter.GetBytes(Triangle(index, 628, 157) / 64f * (index % 13)))]),
        ("noise", () => Noise(4096)),
        ("runs", () => [.. Enumerable.Range(0, 200_000).Select(index => (byte)(index / 300 % 5))]),
        ("triangle", () => MeshXFormat.ToArray(FixtureCatalog.Meshes["triangle"](), AssetEncoding.Plain)),
        ("two_chunks", () => [.. Enumerable.Range(0, (Lz4Chunks.ChunkBytes >> 2) + 1024)
            .SelectMany(index => BitConverter.GetBytes(Triangle(index, 2094, 100) / 4f))]),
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

    // Integers and quarters are exact on every runtime, where MathF.Sin and MathF.Cos differ by platform.
    private static int Triangle(int index, int period, int amplitude)
    {
        int phase = index % period;
        int rising = phase < period / 2 ? phase : period - phase;
        return rising * 2 * amplitude / period * 2 - amplitude;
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
