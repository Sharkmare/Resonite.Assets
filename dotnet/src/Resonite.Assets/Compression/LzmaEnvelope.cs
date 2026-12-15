using SevenZip;
using SevenZip.Compression.LZMA;

namespace Resonite.Assets.Compression;

// Uses the coder settings of Elements.Core LZMAHelper, so the output matches the engine byte for byte.
public static class LzmaEnvelope
{
    private const int PropertyBytes = 5;

    private static readonly CoderPropID[] PropertyIds =
    [
        CoderPropID.DictionarySize, CoderPropID.PosStateBits, CoderPropID.LitContextBits, CoderPropID.LitPosBits,
        CoderPropID.Algorithm, CoderPropID.NumFastBytes, CoderPropID.MatchFinder, CoderPropID.EndMarker,
    ];

    private static readonly object[] PropertyValues = [1 << 21, 2, 3, 0, 2, 32, "bt4", false];

    public static void Compress(ReadOnlySpan<byte> raw, Stream output)
    {
        var encoder = new Encoder();
        encoder.SetCoderProperties(PropertyIds, PropertyValues);
        using var source = new MemoryStream(raw.ToArray(), writable: false);
        using var packed = new MemoryStream();
        encoder.Code(source, packed, -1, -1, null);

        using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Flush();
        encoder.WriteCoderProperties(output);
        writer.Write((long)raw.Length);
        writer.Write(packed.Length);
        writer.Flush();
        packed.Position = 0;
        packed.CopyTo(output);
    }

    public static byte[] Decompress(Stream input)
    {
        var properties = new byte[PropertyBytes];
        input.ReadExactly(properties);
        using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
        long rawLength = reader.ReadInt64();
        long storedLength = reader.ReadInt64();
        if (rawLength < 0 || rawLength > Array.MaxLength)
            throw new InvalidDataException($"LZMA raw length {rawLength} is out of range.");

        var decoder = new Decoder();
        decoder.SetDecoderProperties(properties);
        using var output = new MemoryStream((int)rawLength);
        decoder.Code(input, output, storedLength, rawLength, null);
        if (output.Length != rawLength)
            throw new InvalidDataException($"LZMA stream decodes to {output.Length} bytes, its header says {rawLength}.");
        return output.ToArray();
    }
}
