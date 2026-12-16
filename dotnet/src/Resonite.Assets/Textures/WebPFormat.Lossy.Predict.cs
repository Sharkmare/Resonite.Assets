namespace Resonite.Assets.Textures;

public static partial class WebPFormat
{
    private const int DcTransformRound = 4;
    private const int TransformScaleOne = 20091, TransformScaleTwo = 35468;

    private static int LumaIndex(int x, int y) => (y + 1) * WorkBytesPerRow + x + 1;

    private static int ChromaIndex(int x, int y) => (y + 1) * ChromaWorkBytesPerRow + x + 1;

    private static void Reconstruct(LossyFrame frame, MacroblockState macroblock, byte[] luma, byte[] blue, byte[] red, int column, int row)
    {
        FillLumaBorders(frame, luma, column, row);
        FillChromaBorders(frame.ChromaBlue, frame.ChromaStride, blue, column, row);
        FillChromaBorders(frame.ChromaRed, frame.ChromaStride, red, column, row);
        if (macroblock.LumaMode == LumaSubblockPrediction)
        {
            for (int index = 0; index < 16; index++)
            {
                int origin = LumaIndex((index & 3) * 4, (index >> 2) * 4);
                PredictSubblock(luma, origin, macroblock.SubblockModes[index]);
                AddResidual(macroblock.Coefficients, LumaCoefficientOffset + index * 16, luma, origin, WorkBytesPerRow);
            }
        }
        else
        {
            PredictWhole(luma, LumaIndex(0, 0), WorkBytesPerRow, 16, macroblock.LumaMode, column > 0, row > 0);
            for (int index = 0; index < 16; index++)
                AddResidual(macroblock.Coefficients, LumaCoefficientOffset + index * 16, luma, LumaIndex((index & 3) * 4, (index >> 2) * 4), WorkBytesPerRow);
        }
        PredictWhole(blue, ChromaIndex(0, 0), ChromaWorkBytesPerRow, 8, macroblock.ChromaMode, column > 0, row > 0);
        PredictWhole(red, ChromaIndex(0, 0), ChromaWorkBytesPerRow, 8, macroblock.ChromaMode, column > 0, row > 0);
        for (int index = 0; index < 4; index++)
        {
            int origin = ChromaIndex((index & 1) * 4, (index >> 1) * 4);
            AddResidual(macroblock.Coefficients, BlueCoefficientOffset + index * 16, blue, origin, ChromaWorkBytesPerRow);
            AddResidual(macroblock.Coefficients, RedCoefficientOffset + index * 16, red, origin, ChromaWorkBytesPerRow);
        }
        StoreBlock(frame.Luma, frame.LumaStride, luma, LumaIndex(0, 0), WorkBytesPerRow, 16, column * 16, row * 16);
        StoreBlock(frame.ChromaBlue, frame.ChromaStride, blue, ChromaIndex(0, 0), ChromaWorkBytesPerRow, 8, column * 8, row * 8);
        StoreBlock(frame.ChromaRed, frame.ChromaStride, red, ChromaIndex(0, 0), ChromaWorkBytesPerRow, 8, column * 8, row * 8);
    }

    private static void StoreBlock(byte[] plane, int stride, byte[] work, int origin, int workStride, int size, int x, int y)
    {
        for (int line = 0; line < size; line++) Buffer.BlockCopy(work, origin + line * workStride, plane, (y + line) * stride + x, size);
    }

    /// <summary>Edges outside the frame read as 127 above and 129 left, which the format fixes.</summary>
    private static void FillLumaBorders(LossyFrame frame, byte[] work, int column, int row)
    {
        int x0 = column * 16, y0 = row * 16, stride = frame.LumaStride;
        int topRow = LumaIndex(-1, -1);
        if (row == 0)
        {
            for (int index = 0; index < 1 + 16 + 4; index++) work[topRow + index] = AboveEdgeValue;
        }
        else
        {
            int above = (y0 - 1) * stride;
            work[topRow] = column == 0 ? LeftEdgeValue : frame.Luma[above + x0 - 1];
            Buffer.BlockCopy(frame.Luma, above + x0, work, topRow + 1, 16);
            if (column < frame.MacroblocksWide - 1) Buffer.BlockCopy(frame.Luma, above + x0 + 16, work, topRow + 17, 4);
            else for (int index = 0; index < 4; index++) work[topRow + 17 + index] = frame.Luma[above + x0 + 15];
        }
        for (int line = 0; line < 16; line++) work[LumaIndex(-1, line)] = column == 0 ? LeftEdgeValue : frame.Luma[(y0 + line) * stride + x0 - 1];
        foreach (int line in new[] { 3, 7, 11 }) Buffer.BlockCopy(work, topRow + 17, work, LumaIndex(16, line), 4);
    }

    private static void FillChromaBorders(byte[] plane, int stride, byte[] work, int column, int row)
    {
        int x0 = column * 8, y0 = row * 8, topRow = ChromaIndex(-1, -1);
        if (row == 0)
        {
            for (int index = 0; index < 9; index++) work[topRow + index] = AboveEdgeValue;
        }
        else
        {
            work[topRow] = column == 0 ? LeftEdgeValue : plane[(y0 - 1) * stride + x0 - 1];
            Buffer.BlockCopy(plane, (y0 - 1) * stride + x0, work, topRow + 1, 8);
        }
        for (int line = 0; line < 8; line++) work[ChromaIndex(-1, line)] = column == 0 ? LeftEdgeValue : plane[(y0 + line) * stride + x0 - 1];
    }

    private static byte Clip(int value) => (byte)(value < 0 ? 0 : value > 255 ? 255 : value);

    /// <summary>The 16x16 luma and 8x8 chroma predictors share their four modes.</summary>
    private static void PredictWhole(byte[] work, int origin, int stride, int size, int mode, bool leftAvailable, bool topAvailable)
    {
        int shift = size == 16 ? 4 : 3;
        switch (mode)
        {
            case LumaDcPrediction:
                int sum = 0, count = 0;
                if (topAvailable)
                {
                    for (int x = 0; x < size; x++) sum += work[origin - stride + x];
                    count++;
                }
                if (leftAvailable)
                {
                    for (int y = 0; y < size; y++) sum += work[origin + y * stride - 1];
                    count++;
                }
                int dc = count == 0 ? 128 : count == 2 ? sum + size >> shift + 1 : sum + (size >> 1) >> shift;
                for (int y = 0; y < size; y++) Array.Fill(work, (byte)dc, origin + y * stride, size);
                break;
            case LumaVerticalPrediction:
                for (int y = 0; y < size; y++) Buffer.BlockCopy(work, origin - stride, work, origin + y * stride, size);
                break;
            case LumaHorizontalPrediction:
                for (int y = 0; y < size; y++) Array.Fill(work, work[origin + y * stride - 1], origin + y * stride, size);
                break;
            default:
                int topLeft = work[origin - stride - 1];
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++) work[origin + y * stride + x] = Clip(work[origin + y * stride - 1] + work[origin - stride + x] - topLeft);
                break;
        }
    }

    private static int Average3(int a, int b, int c) => a + 2 * b + c + 2 >> 2;

    private static int Average2(int a, int b) => a + b + 1 >> 1;

    private static void PredictSubblock(byte[] work, int origin, int mode)
    {
        const int bps = WorkBytesPerRow;
        int topLeft = work[origin - bps - 1];
        int a = work[origin - bps], b = work[origin - bps + 1], c = work[origin - bps + 2], d = work[origin - bps + 3];
        int e = work[origin - bps + 4], f = work[origin - bps + 5], g = work[origin - bps + 6], h = work[origin - bps + 7];
        int i = work[origin - 1], j = work[origin + bps - 1], k = work[origin + 2 * bps - 1], l = work[origin + 3 * bps - 1];
        void Put(int x, int y, int value) => work[origin + y * bps + x] = (byte)value;
        switch (mode)
        {
            case 0:
                int dc = 4;
                for (int index = 0; index < 4; index++) dc += work[origin - bps + index] + work[origin + index * bps - 1];
                dc >>= 3;
                for (int y = 0; y < 4; y++) Array.Fill(work, (byte)dc, origin + y * bps, 4);
                break;
            case 1:
                for (int y = 0; y < 4; y++)
                    for (int x = 0; x < 4; x++) Put(x, y, Clip(work[origin + y * bps - 1] + work[origin - bps + x] - topLeft));
                break;
            case 2:
                int[] vertical = [Average3(topLeft, a, b), Average3(a, b, c), Average3(b, c, d), Average3(c, d, e)];
                for (int y = 0; y < 4; y++)
                    for (int x = 0; x < 4; x++) Put(x, y, vertical[x]);
                break;
            case 3:
                int[] horizontal = [Average3(topLeft, i, j), Average3(i, j, k), Average3(j, k, l), Average3(k, l, l)];
                for (int y = 0; y < 4; y++) Array.Fill(work, (byte)horizontal[y], origin + y * bps, 4);
                break;
            case 4:
                Put(0, 0, Average3(a, b, c));
                Put(1, 0, Average3(b, c, d)); Put(0, 1, Average3(b, c, d));
                Put(2, 0, Average3(c, d, e)); Put(1, 1, Average3(c, d, e)); Put(0, 2, Average3(c, d, e));
                Put(3, 0, Average3(d, e, f)); Put(2, 1, Average3(d, e, f)); Put(1, 2, Average3(d, e, f)); Put(0, 3, Average3(d, e, f));
                Put(3, 1, Average3(e, f, g)); Put(2, 2, Average3(e, f, g)); Put(1, 3, Average3(e, f, g));
                Put(3, 2, Average3(f, g, h)); Put(2, 3, Average3(f, g, h));
                Put(3, 3, Average3(g, h, h));
                break;
            case 5:
                Put(0, 3, Average3(j, k, l));
                Put(1, 3, Average3(i, j, k)); Put(0, 2, Average3(i, j, k));
                Put(2, 3, Average3(topLeft, i, j)); Put(1, 2, Average3(topLeft, i, j)); Put(0, 1, Average3(topLeft, i, j));
                Put(3, 3, Average3(a, topLeft, i)); Put(2, 2, Average3(a, topLeft, i)); Put(1, 1, Average3(a, topLeft, i)); Put(0, 0, Average3(a, topLeft, i));
                Put(3, 2, Average3(b, a, topLeft)); Put(2, 1, Average3(b, a, topLeft)); Put(1, 0, Average3(b, a, topLeft));
                Put(3, 1, Average3(c, b, a)); Put(2, 0, Average3(c, b, a));
                Put(3, 0, Average3(d, c, b));
                break;
            case 6:
                Put(0, 0, Average2(topLeft, a)); Put(1, 2, Average2(topLeft, a));
                Put(1, 0, Average2(a, b)); Put(2, 2, Average2(a, b));
                Put(2, 0, Average2(b, c)); Put(3, 2, Average2(b, c));
                Put(3, 0, Average2(c, d));
                Put(0, 3, Average3(k, j, i));
                Put(0, 2, Average3(j, i, topLeft));
                Put(0, 1, Average3(i, topLeft, a)); Put(1, 3, Average3(i, topLeft, a));
                Put(1, 1, Average3(topLeft, a, b)); Put(2, 3, Average3(topLeft, a, b));
                Put(2, 1, Average3(a, b, c)); Put(3, 3, Average3(a, b, c));
                Put(3, 1, Average3(b, c, d));
                break;
            case 7:
                Put(0, 0, Average2(a, b));
                Put(1, 0, Average2(b, c)); Put(0, 2, Average2(b, c));
                Put(2, 0, Average2(c, d)); Put(1, 2, Average2(c, d));
                Put(3, 0, Average2(d, e)); Put(2, 2, Average2(d, e));
                Put(0, 1, Average3(a, b, c));
                Put(1, 1, Average3(b, c, d)); Put(0, 3, Average3(b, c, d));
                Put(2, 1, Average3(c, d, e)); Put(1, 3, Average3(c, d, e));
                Put(3, 1, Average3(d, e, f)); Put(2, 3, Average3(d, e, f));
                Put(3, 2, Average3(e, f, g));
                Put(3, 3, Average3(f, g, h));
                break;
            case 8:
                Put(0, 0, Average2(i, topLeft)); Put(2, 1, Average2(i, topLeft));
                Put(0, 1, Average2(j, i)); Put(2, 2, Average2(j, i));
                Put(0, 2, Average2(k, j)); Put(2, 3, Average2(k, j));
                Put(0, 3, Average2(l, k));
                Put(3, 0, Average3(a, b, c));
                Put(2, 0, Average3(topLeft, a, b));
                Put(1, 0, Average3(i, topLeft, a)); Put(3, 1, Average3(i, topLeft, a));
                Put(1, 1, Average3(j, i, topLeft)); Put(3, 2, Average3(j, i, topLeft));
                Put(1, 2, Average3(k, j, i)); Put(3, 3, Average3(k, j, i));
                Put(1, 3, Average3(l, k, j));
                break;
            default:
                Put(0, 0, Average2(i, j));
                Put(2, 0, Average2(j, k)); Put(0, 1, Average2(j, k));
                Put(2, 1, Average2(k, l)); Put(0, 2, Average2(k, l));
                Put(1, 0, Average3(i, j, k));
                Put(3, 0, Average3(j, k, l)); Put(1, 1, Average3(j, k, l));
                Put(3, 1, Average3(k, l, l)); Put(1, 2, Average3(k, l, l));
                Put(3, 2, l); Put(2, 2, l); Put(0, 3, l); Put(1, 3, l); Put(2, 3, l); Put(3, 3, l);
                break;
        }
    }

    private static int MultiplyOne(int value) => (value * TransformScaleOne >> 16) + value;

    private static int MultiplyTwo(int value) => value * TransformScaleTwo >> 16;

    private static void AddResidual(int[] coefficients, int offset, byte[] work, int origin, int stride)
    {
        bool any = false;
        for (int index = 0; index < 16 && !any; index++) any = coefficients[offset + index] != 0;
        if (!any) return;
        Span<int> temporary = stackalloc int[16];
        for (int index = 0; index < 4; index++)
        {
            int in0 = coefficients[offset + index], in4 = coefficients[offset + 4 + index], in8 = coefficients[offset + 8 + index], in12 = coefficients[offset + 12 + index];
            int a = in0 + in8, b = in0 - in8, c = MultiplyTwo(in4) - MultiplyOne(in12), d = MultiplyOne(in4) + MultiplyTwo(in12);
            temporary[index * 4] = a + d;
            temporary[index * 4 + 1] = b + c;
            temporary[index * 4 + 2] = b - c;
            temporary[index * 4 + 3] = a - d;
        }
        for (int line = 0; line < 4; line++)
        {
            int dc = temporary[line] + DcTransformRound;
            int a = dc + temporary[8 + line], b = dc - temporary[8 + line];
            int c = MultiplyTwo(temporary[4 + line]) - MultiplyOne(temporary[12 + line]), d = MultiplyOne(temporary[4 + line]) + MultiplyTwo(temporary[12 + line]);
            int row = origin + line * stride;
            work[row] = Clip(work[row] + (a + d >> 3));
            work[row + 1] = Clip(work[row + 1] + (b + c >> 3));
            work[row + 2] = Clip(work[row + 2] + (b - c >> 3));
            work[row + 3] = Clip(work[row + 3] + (a - d >> 3));
        }
    }
}
