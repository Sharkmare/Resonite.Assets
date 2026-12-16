namespace Resonite.Assets.Textures;

public static partial class WebPFormat
{
    private static PixelImage DecodeLossy(byte[] file, int start, int length, Chunk? alpha) =>
        throw new NotSupportedException("Lossy WebP (VP8) is not decoded yet.");
}
