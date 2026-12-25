using System.Buffers.Binary;
using static Resonite.Assets.Textures.IntegerMath;

namespace Resonite.Assets.Textures;

public static partial class WebPFormat
{
    private const int KeyFrameTagBytes = 3;
    private const int KeyFrameHeaderBytes = 10;
    private const int MacroblockSize = 16;
    private const int SegmentCount = 4;
    private const int BlockTypes = 4;
    private const int CoefficientBandCount = 8;
    private const int ContextCount = 3;
    private const int TokenProbabilityCount = 11;
    private const int SubblockModeCount = 10;
    private const int SubblockProbabilityCount = 9;
    private const int ExtraBitRowStride = 12;
    private const int OverreadLimit = 4;
    private const int ProbabilityHalf = 128;
    private const int MaxQuantizerIndex = 127;
    private const int MaxChromaDcQuantizerIndex = 117;
    private const int Y2AcScale = 101581;
    private const int Y2AcMinimum = 8;
    private const int BlockTypeLumaAfterY2 = 0, BlockTypeY2 = 1, BlockTypeChroma = 2, BlockTypeLumaWithDc = 3;
    private const int LumaDcPrediction = 0, LumaVerticalPrediction = 1, LumaHorizontalPrediction = 2, LumaTrueMotionPrediction = 3, LumaSubblockPrediction = 4;

    private sealed class BoolDecoder
    {
        private readonly byte[] data;
        private readonly int end;
        private int position;
        private uint value;
        private int range = 255;
        private int bitCount;

        public BoolDecoder(byte[] data, int start, int end)
        {
            this.data = data;
            this.end = end;
            position = start;
            value = (uint)(NextByte() << 8);
            value |= (uint)NextByte();
        }

        private int NextByte()
        {
            if (position < end) return data[position++];
            position++;
            if (position > end + OverreadLimit) throw new InvalidDataException("A lossy WebP partition ends early.");
            return 0;
        }

        public int ReadBool(int probability)
        {
            int split = 1 + ((range - 1) * probability >> 8);
            uint splitValue = (uint)split << 8;
            int bit;
            if (value >= splitValue)
            {
                bit = 1;
                range -= split;
                value -= splitValue;
            }
            else
            {
                bit = 0;
                range = split;
            }
            while (range < 128)
            {
                value <<= 1;
                range <<= 1;
                if (++bitCount == 8)
                {
                    bitCount = 0;
                    value |= (uint)NextByte();
                }
            }
            return bit;
        }

        public bool ReadFlag() => ReadBool(ProbabilityHalf) == 1;

        public int ReadLiteral(int bits)
        {
            int result = 0;
            for (int bit = 0; bit < bits; bit++) result = result << 1 | ReadBool(ProbabilityHalf);
            return result;
        }

        public int ReadSigned(int bits)
        {
            int magnitude = ReadLiteral(bits);
            return ReadFlag() ? -magnitude : magnitude;
        }

        public int ReadOptionalSigned(int bits) => ReadFlag() ? ReadSigned(bits) : 0;

        public int ReadTree(sbyte[] tree, byte[] probabilities, int probabilityStart, int node = 0)
        {
            do node = tree[node + ReadBool(probabilities[probabilityStart + (node >> 1)])];
            while (node > 0);
            return -node;
        }
    }

    private sealed class SegmentQuantizers
    {
        public readonly int[] LumaDc = new int[SegmentCount], LumaAc = new int[SegmentCount];
        public readonly int[] Y2Dc = new int[SegmentCount], Y2Ac = new int[SegmentCount];
        public readonly int[] ChromaDc = new int[SegmentCount], ChromaAc = new int[SegmentCount];
    }

    private sealed class LossyHeader
    {
        public bool SegmentationEnabled, UpdateSegmentMap, AbsoluteSegmentValues, SimpleFilter, FilterAdjustments, UseSkipProbability;
        public readonly int[] SegmentQuantizer = new int[SegmentCount], SegmentFilterLevel = new int[SegmentCount];
        public readonly byte[] SegmentProbabilities = [255, 255, 255];
        public readonly int[] ReferenceFilterDelta = new int[4], ModeFilterDelta = new int[4];
        public int FilterLevel, Sharpness, PartitionCount, SkipProbability;
        public int BaseQuantizer, LumaDcDelta, Y2DcDelta, Y2AcDelta, ChromaDcDelta, ChromaAcDelta;
        public byte[] CoefficientProbabilities = [];
    }

    private static PixelImage DecodeLossy(byte[] file, int start, int length, Chunk? alpha)
    {
        if (length < KeyFrameHeaderBytes) throw new InvalidDataException($"The VP8 chunk holds {length} bytes, not even its {KeyFrameHeaderBytes} byte header.");
        int tag = file[start] | file[start + 1] << 8 | file[start + 2] << 16;
        if ((tag & 1) != 0) throw new InvalidDataException("The VP8 frame is not a key frame.");
        int version = tag >> 1 & 7;
        if (version > 3) throw new InvalidDataException($"The VP8 profile is {version}, not 0 to 3.");
        int firstPartitionSize = tag >> 5;
        if (file[start + 3] != 0x9D || file[start + 4] != 0x01 || file[start + 5] != 0x2A) throw new InvalidDataException("The VP8 frame lacks its 9D 01 2A start code.");
        int width = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(start + 6)) & 0x3FFF, height = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(start + 8)) & 0x3FFF;
        if (width == 0 || height == 0) throw new InvalidDataException($"The VP8 frame is {width}x{height}.");
        int firstPartitionStart = start + KeyFrameHeaderBytes, end = start + length;
        if (firstPartitionStart + firstPartitionSize > end) throw new InvalidDataException($"The VP8 first partition of {firstPartitionSize} bytes runs past the chunk.");

        var bits = new BoolDecoder(file, firstPartitionStart, firstPartitionStart + firstPartitionSize);
        LossyHeader header = ReadLossyHeader(bits);
        BoolDecoder[] tokenPartitions = OpenTokenPartitions(file, firstPartitionStart + firstPartitionSize, end, header.PartitionCount);

        int macroblocksWide = DivideUp(width, MacroblockSize), macroblocksHigh = DivideUp(height, MacroblockSize);
        var frame = new LossyFrame(width, height, macroblocksWide, macroblocksHigh);
        DecodeMacroblocks(bits, tokenPartitions, header, frame);
        if (header.FilterLevel != 0) ApplyLoopFilter(frame, header);

        byte[]? alphaPlane = alpha == null ? null : DecodeAlphaPlane(file, alpha, width, height);
        return YuvToImage(frame, alphaPlane);
    }

    private static LossyHeader ReadLossyHeader(BoolDecoder bits)
    {
        var header = new LossyHeader();
        bits.ReadFlag();
        bits.ReadFlag();
        header.SegmentationEnabled = bits.ReadFlag();
        if (header.SegmentationEnabled)
        {
            header.UpdateSegmentMap = bits.ReadFlag();
            bool updateData = bits.ReadFlag();
            if (updateData)
            {
                header.AbsoluteSegmentValues = bits.ReadFlag();
                for (int segment = 0; segment < SegmentCount; segment++) header.SegmentQuantizer[segment] = bits.ReadOptionalSigned(7);
                for (int segment = 0; segment < SegmentCount; segment++) header.SegmentFilterLevel[segment] = bits.ReadOptionalSigned(6);
            }
            if (header.UpdateSegmentMap)
            {
                for (int node = 0; node < 3; node++) header.SegmentProbabilities[node] = bits.ReadFlag() ? (byte)bits.ReadLiteral(8) : (byte)255;
            }
        }
        header.SimpleFilter = bits.ReadFlag();
        header.FilterLevel = bits.ReadLiteral(6);
        header.Sharpness = bits.ReadLiteral(3);
        header.FilterAdjustments = bits.ReadFlag();
        if (header.FilterAdjustments && bits.ReadFlag())
        {
            for (int index = 0; index < 4; index++)
                if (bits.ReadFlag()) header.ReferenceFilterDelta[index] = bits.ReadSigned(6);
            for (int index = 0; index < 4; index++)
                if (bits.ReadFlag()) header.ModeFilterDelta[index] = bits.ReadSigned(6);
        }
        header.PartitionCount = 1 << bits.ReadLiteral(2);
        header.BaseQuantizer = bits.ReadLiteral(7);
        header.LumaDcDelta = bits.ReadOptionalSigned(4);
        header.Y2DcDelta = bits.ReadOptionalSigned(4);
        header.Y2AcDelta = bits.ReadOptionalSigned(4);
        header.ChromaDcDelta = bits.ReadOptionalSigned(4);
        header.ChromaAcDelta = bits.ReadOptionalSigned(4);
        bits.ReadFlag();
        header.CoefficientProbabilities = (byte[])DefaultCoefficientProbabilities.Clone();
        for (int index = 0; index < CoefficientUpdateProbabilities.Length; index++)
            if (bits.ReadBool(CoefficientUpdateProbabilities[index]) == 1) header.CoefficientProbabilities[index] = (byte)bits.ReadLiteral(8);
        header.UseSkipProbability = bits.ReadFlag();
        if (header.UseSkipProbability) header.SkipProbability = bits.ReadLiteral(8);
        return header;
    }

    private static BoolDecoder[] OpenTokenPartitions(byte[] file, int start, int end, int count)
    {
        int sizeTableBytes = 3 * (count - 1);
        if (start + sizeTableBytes > end) throw new InvalidDataException("The VP8 chunk ends inside its partition size table.");
        var partitions = new BoolDecoder[count];
        int position = start + sizeTableBytes;
        for (int index = 0; index < count; index++)
        {
            int size = index < count - 1 ? ReadUInt24(file.AsSpan(start + 3 * index)) : end - position;
            if (position + size > end) throw new InvalidDataException($"VP8 partition {index} of {size} bytes runs past the chunk.");
            partitions[index] = new BoolDecoder(file, position, position + size);
            position += size;
        }
        return partitions;
    }

    private static SegmentQuantizers BuildQuantizers(LossyHeader header)
    {
        var quantizers = new SegmentQuantizers();
        for (int segment = 0; segment < SegmentCount; segment++)
        {
            int index = header.BaseQuantizer;
            if (header.SegmentationEnabled) index = header.AbsoluteSegmentValues ? header.SegmentQuantizer[segment] : index + header.SegmentQuantizer[segment];
            quantizers.LumaDc[segment] = DcQuantizerSteps[Math.Clamp(index + header.LumaDcDelta, 0, MaxQuantizerIndex)];
            quantizers.LumaAc[segment] = AcQuantizerSteps[Math.Clamp(index, 0, MaxQuantizerIndex)];
            quantizers.Y2Dc[segment] = DcQuantizerSteps[Math.Clamp(index + header.Y2DcDelta, 0, MaxQuantizerIndex)] * 2;
            quantizers.Y2Ac[segment] = Math.Max(AcQuantizerSteps[Math.Clamp(index + header.Y2AcDelta, 0, MaxQuantizerIndex)] * Y2AcScale >> 16, Y2AcMinimum);
            quantizers.ChromaDc[segment] = DcQuantizerSteps[Math.Clamp(index + header.ChromaDcDelta, 0, MaxChromaDcQuantizerIndex)];
            quantizers.ChromaAc[segment] = AcQuantizerSteps[Math.Clamp(index + header.ChromaAcDelta, 0, MaxQuantizerIndex)];
        }
        return quantizers;
    }

    private sealed class LossyFrame(int width, int height, int macroblocksWide, int macroblocksHigh)
    {
        public readonly int Width = width, Height = height, MacroblocksWide = macroblocksWide, MacroblocksHigh = macroblocksHigh;
        public readonly int LumaStride = macroblocksWide * MacroblockSize, ChromaStride = macroblocksWide * 8;
        public readonly byte[] Luma = new byte[macroblocksWide * MacroblockSize * macroblocksHigh * MacroblockSize];
        public readonly byte[] ChromaBlue = new byte[macroblocksWide * 8 * macroblocksHigh * 8];
        public readonly byte[] ChromaRed = new byte[macroblocksWide * 8 * macroblocksHigh * 8];
        public readonly MacroblockFilter[] Filters = new MacroblockFilter[macroblocksWide * macroblocksHigh];
    }

    private struct MacroblockFilter
    {
        public int Limit, InteriorLimit, HighVarianceThreshold;
        public bool Inner;
    }

    private static int FilterLevelFor(LossyHeader header, int segment, bool subblockPrediction)
    {
        int level = header.FilterLevel;
        if (header.SegmentationEnabled)
        {
            level = header.SegmentFilterLevel[segment];
            if (!header.AbsoluteSegmentValues) level += header.FilterLevel;
        }
        if (header.FilterAdjustments)
        {
            level += header.ReferenceFilterDelta[0];
            if (subblockPrediction) level += header.ModeFilterDelta[0];
        }
        return Math.Clamp(level, 0, 63);
    }

    private static MacroblockFilter FilterStrength(LossyHeader header, int segment, bool subblockPrediction)
    {
        int level = FilterLevelFor(header, segment, subblockPrediction);
        var strength = new MacroblockFilter { Inner = subblockPrediction };
        if (level == 0) return strength;
        int interior = level;
        if (header.Sharpness > 0)
        {
            interior >>= header.Sharpness > 4 ? 2 : 1;
            if (interior > 9 - header.Sharpness) interior = 9 - header.Sharpness;
        }
        if (interior < 1) interior = 1;
        strength.InteriorLimit = interior;
        strength.Limit = 2 * level + interior;
        strength.HighVarianceThreshold = level >= 40 ? 2 : level >= 15 ? 1 : 0;
        return strength;
    }
}
