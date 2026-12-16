namespace Resonite.Assets.Textures;

public static partial class WebPFormat
{
    private static int ClampSigned(int value, int limit) => value < -limit ? -limit : value > limit - 1 ? limit - 1 : value;

    private static int SignedByte(int value) => ClampSigned(value, 128);

    private static int SignedNibble(int value) => ClampSigned(value, 16);

    private static bool NeedsSimpleFilter(byte[] plane, int at, int step, int threshold) =>
        4 * Math.Abs(plane[at - step] - plane[at]) + Math.Abs(plane[at - 2 * step] - plane[at + step]) <= threshold;

    private static bool NeedsFilter(byte[] plane, int at, int step, int edgeThreshold, int interiorThreshold)
    {
        if (!NeedsSimpleFilter(plane, at, step, edgeThreshold)) return false;
        int p3 = plane[at - 4 * step], p2 = plane[at - 3 * step], p1 = plane[at - 2 * step], p0 = plane[at - step];
        int q0 = plane[at], q1 = plane[at + step], q2 = plane[at + 2 * step], q3 = plane[at + 3 * step];
        return Math.Abs(p3 - p2) <= interiorThreshold && Math.Abs(p2 - p1) <= interiorThreshold && Math.Abs(p1 - p0) <= interiorThreshold &&
               Math.Abs(q3 - q2) <= interiorThreshold && Math.Abs(q2 - q1) <= interiorThreshold && Math.Abs(q1 - q0) <= interiorThreshold;
    }

    private static bool HighVariance(byte[] plane, int at, int step, int threshold) =>
        Math.Abs(plane[at - 2 * step] - plane[at - step]) > threshold || Math.Abs(plane[at + step] - plane[at]) > threshold;

    private static void FilterEdgePair(byte[] plane, int at, int step)
    {
        int p1 = plane[at - 2 * step], p0 = plane[at - step], q0 = plane[at], q1 = plane[at + step];
        int a = 3 * (q0 - p0) + SignedByte(p1 - q1);
        int a1 = SignedNibble(a + 4 >> 3), a2 = SignedNibble(a + 3 >> 3);
        plane[at - step] = Clip(p0 + a2);
        plane[at] = Clip(q0 - a1);
    }

    private static void FilterInnerFour(byte[] plane, int at, int step)
    {
        int p1 = plane[at - 2 * step], p0 = plane[at - step], q0 = plane[at], q1 = plane[at + step];
        int a = 3 * (q0 - p0);
        int a1 = SignedNibble(a + 4 >> 3), a2 = SignedNibble(a + 3 >> 3), a3 = a1 + 1 >> 1;
        plane[at - 2 * step] = Clip(p1 + a3);
        plane[at - step] = Clip(p0 + a2);
        plane[at] = Clip(q0 - a1);
        plane[at + step] = Clip(q1 - a3);
    }

    private static void FilterEdgeSix(byte[] plane, int at, int step)
    {
        int p2 = plane[at - 3 * step], p1 = plane[at - 2 * step], p0 = plane[at - step];
        int q0 = plane[at], q1 = plane[at + step], q2 = plane[at + 2 * step];
        int a = SignedByte(3 * (q0 - p0) + SignedByte(p1 - q1));
        int a1 = 27 * a + 63 >> 7, a2 = 18 * a + 63 >> 7, a3 = 9 * a + 63 >> 7;
        plane[at - 3 * step] = Clip(p2 + a3);
        plane[at - 2 * step] = Clip(p1 + a2);
        plane[at - step] = Clip(p0 + a1);
        plane[at] = Clip(q0 - a1);
        plane[at + step] = Clip(q1 - a2);
        plane[at + 2 * step] = Clip(q2 - a3);
    }

    private static void FilterLoop(byte[] plane, int at, int across, int along, int count, int limit, int interior, int highVariance, bool macroblockEdge)
    {
        int edgeThreshold = 2 * limit + 1;
        for (int index = 0; index < count; index++, at += along)
        {
            if (!NeedsFilter(plane, at, across, edgeThreshold, interior)) continue;
            if (HighVariance(plane, at, across, highVariance)) FilterEdgePair(plane, at, across);
            else if (macroblockEdge) FilterEdgeSix(plane, at, across);
            else FilterInnerFour(plane, at, across);
        }
    }

    private static void SimpleFilterLoop(byte[] plane, int at, int across, int along, int limit)
    {
        int threshold = 2 * limit + 1;
        for (int index = 0; index < 16; index++, at += along)
            if (NeedsSimpleFilter(plane, at, across, threshold)) FilterEdgePair(plane, at, across);
    }

    private static void ApplyLoopFilter(LossyFrame frame, LossyHeader header)
    {
        for (int row = 0; row < frame.MacroblocksHigh; row++)
        {
            for (int column = 0; column < frame.MacroblocksWide; column++)
            {
                MacroblockFilter filter = frame.Filters[row * frame.MacroblocksWide + column];
                if (filter.Limit == 0) continue;
                int lumaAt = row * 16 * frame.LumaStride + column * 16, chromaAt = row * 8 * frame.ChromaStride + column * 8;
                if (header.SimpleFilter) FilterSimple(frame, filter, lumaAt, column, row);
                else FilterComplex(frame, filter, lumaAt, chromaAt, column, row);
            }
        }
    }

    private static void FilterSimple(LossyFrame frame, MacroblockFilter filter, int lumaAt, int column, int row)
    {
        int stride = frame.LumaStride;
        if (column > 0) SimpleFilterLoop(frame.Luma, lumaAt, 1, stride, filter.Limit + 4);
        if (filter.Inner)
            for (int edge = 4; edge < 16; edge += 4) SimpleFilterLoop(frame.Luma, lumaAt + edge, 1, stride, filter.Limit);
        if (row > 0) SimpleFilterLoop(frame.Luma, lumaAt, stride, 1, filter.Limit + 4);
        if (filter.Inner)
            for (int edge = 4; edge < 16; edge += 4) SimpleFilterLoop(frame.Luma, lumaAt + edge * stride, stride, 1, filter.Limit);
    }

    private static void FilterComplex(LossyFrame frame, MacroblockFilter filter, int lumaAt, int chromaAt, int column, int row)
    {
        int stride = frame.LumaStride, chromaStride = frame.ChromaStride, interior = filter.InteriorLimit, variance = filter.HighVarianceThreshold;
        if (column > 0)
        {
            FilterLoop(frame.Luma, lumaAt, 1, stride, 16, filter.Limit + 4, interior, variance, true);
            FilterLoop(frame.ChromaBlue, chromaAt, 1, chromaStride, 8, filter.Limit + 4, interior, variance, true);
            FilterLoop(frame.ChromaRed, chromaAt, 1, chromaStride, 8, filter.Limit + 4, interior, variance, true);
        }
        if (filter.Inner)
        {
            for (int edge = 4; edge < 16; edge += 4) FilterLoop(frame.Luma, lumaAt + edge, 1, stride, 16, filter.Limit, interior, variance, false);
            FilterLoop(frame.ChromaBlue, chromaAt + 4, 1, chromaStride, 8, filter.Limit, interior, variance, false);
            FilterLoop(frame.ChromaRed, chromaAt + 4, 1, chromaStride, 8, filter.Limit, interior, variance, false);
        }
        if (row > 0)
        {
            FilterLoop(frame.Luma, lumaAt, stride, 1, 16, filter.Limit + 4, interior, variance, true);
            FilterLoop(frame.ChromaBlue, chromaAt, chromaStride, 1, 8, filter.Limit + 4, interior, variance, true);
            FilterLoop(frame.ChromaRed, chromaAt, chromaStride, 1, 8, filter.Limit + 4, interior, variance, true);
        }
        if (filter.Inner)
        {
            for (int edge = 4; edge < 16; edge += 4) FilterLoop(frame.Luma, lumaAt + edge * stride, stride, 1, 16, filter.Limit, interior, variance, false);
            FilterLoop(frame.ChromaBlue, chromaAt + 4 * chromaStride, chromaStride, 1, 8, filter.Limit, interior, variance, false);
            FilterLoop(frame.ChromaRed, chromaAt + 4 * chromaStride, chromaStride, 1, 8, filter.Limit, interior, variance, false);
        }
    }
}
