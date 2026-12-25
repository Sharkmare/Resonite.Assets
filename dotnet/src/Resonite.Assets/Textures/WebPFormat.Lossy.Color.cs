using static Resonite.Assets.Textures.IntegerMath;

namespace Resonite.Assets.Textures;

public static partial class WebPFormat
{
    private const int ColourFixBits = 6;
    private const int ColourOverflowMask = (256 << ColourFixBits) - 1;

    private static int MultiplyHigh(int value, int coefficient) => value * coefficient >> 8;

    private static byte ClipColour(int value) => (byte)((value & ~ColourOverflowMask) == 0 ? value >> ColourFixBits : value < 0 ? 0 : 255);

    private static void WriteRgb(byte[] output, int at, int y, int u, int v)
    {
        int luma = MultiplyHigh(y, 19077);
        output[at] = ClipColour(luma + MultiplyHigh(v, 26149) - 14234);
        output[at + 1] = ClipColour(luma - MultiplyHigh(u, 6419) - MultiplyHigh(v, 13320) + 8708);
        output[at + 2] = ClipColour(luma + MultiplyHigh(u, 33050) - 17685);
    }

    /// <summary>Upsamples chroma the way libwebp's default output does, so the pixels equal its.</summary>
    private static PixelImage YuvToImage(LossyFrame frame, byte[]? alphaPlane)
    {
        int width = frame.Width, height = frame.Height, channels = alphaPlane == null ? 3 : 4;
        var samples = new byte[width * height * channels];
        int chromaRows = DivideUp(height, 2);
        UpsampleRow(frame, 0, -1, 0, 0, samples, channels, alphaPlane);
        for (int pair = 1; pair < chromaRows; pair++)
            UpsampleRow(frame, pair * 2 - 1, pair * 2, pair - 1, pair, samples, channels, alphaPlane);
        if (height % 2 == 0) UpsampleRow(frame, height - 1, -1, chromaRows - 1, chromaRows - 1, samples, channels, alphaPlane);
        if (alphaPlane != null)
            for (int pixel = 0; pixel < width * height; pixel++) samples[pixel * 4 + 3] = alphaPlane[pixel];
        return new PixelImage(width, height, alphaPlane == null ? PixelLayout.Rgb : PixelLayout.Rgba, 8, samples);
    }

    private static uint LoadChroma(LossyFrame frame, int row, int x) => (uint)(frame.ChromaBlue[row * frame.ChromaStride + x] | frame.ChromaRed[row * frame.ChromaStride + x] << 16);

    private static void UpsampleRow(LossyFrame frame, int topRow, int bottomRow, int topChroma, int currentChroma, byte[] samples, int channels, byte[]? alpha)
    {
        int width = frame.Width, lastPair = (width - 1) >> 1;
        uint topLeft = LoadChroma(frame, topChroma, 0), left = LoadChroma(frame, currentChroma, 0);
        void Emit(int row, int x, uint chroma) =>
            WriteRgb(samples, (row * width + x) * channels, frame.Luma[row * frame.LumaStride + x], (int)(chroma & 0xFF), (int)(chroma >> 16));
        Emit(topRow, 0, (3 * topLeft + left + 0x00020002u) >> 2);
        if (bottomRow >= 0) Emit(bottomRow, 0, (3 * left + topLeft + 0x00020002u) >> 2);
        for (int x = 1; x <= lastPair; x++)
        {
            uint top = LoadChroma(frame, topChroma, x), current = LoadChroma(frame, currentChroma, x);
            uint average = topLeft + top + left + current + 0x00080008u;
            uint diagonalOneTwo = (average + 2 * (top + left)) >> 3, diagonalZeroThree = (average + 2 * (topLeft + current)) >> 3;
            Emit(topRow, 2 * x - 1, (diagonalOneTwo + topLeft) >> 1);
            Emit(topRow, 2 * x, (diagonalZeroThree + top) >> 1);
            if (bottomRow >= 0)
            {
                Emit(bottomRow, 2 * x - 1, (diagonalZeroThree + left) >> 1);
                Emit(bottomRow, 2 * x, (diagonalOneTwo + current) >> 1);
            }
            topLeft = top;
            left = current;
        }
        if (width % 2 == 0)
        {
            Emit(topRow, width - 1, (3 * topLeft + left + 0x00020002u) >> 2);
            if (bottomRow >= 0) Emit(bottomRow, width - 1, (3 * left + topLeft + 0x00020002u) >> 2);
        }
    }
}
