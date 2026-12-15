namespace Resonite.Assets.Compression;

public enum AssetEncoding : byte
{
    Plain,
    Lz4,
    Lzma,
}

public static class AssetPayload
{
    public static void Write(Stream output, ReadOnlySpan<byte> body, AssetEncoding encoding)
    {
        switch (encoding)
        {
            case AssetEncoding.Plain:
                output.Write(body);
                break;
            case AssetEncoding.Lz4:
                Lz4Chunks.Compress(body, output);
                break;
            case AssetEncoding.Lzma:
                LzmaEnvelope.Compress(body, output);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(encoding), encoding, null);
        }
    }

    public static byte[] Read(Stream input, AssetEncoding encoding) => encoding switch
    {
        AssetEncoding.Plain => ReadToEnd(input),
        AssetEncoding.Lz4 => Lz4Chunks.Decompress(input),
        AssetEncoding.Lzma => LzmaEnvelope.Decompress(input),
        _ => throw new InvalidDataException($"Unknown body encoding {(int)encoding}."),
    };

    private static byte[] ReadToEnd(Stream input)
    {
        using var copy = new MemoryStream();
        input.CopyTo(copy);
        return copy.ToArray();
    }
}
