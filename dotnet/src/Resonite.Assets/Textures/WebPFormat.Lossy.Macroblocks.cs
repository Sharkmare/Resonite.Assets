namespace Resonite.Assets.Textures;

public static partial class WebPFormat
{
    private const int WorkBytesPerRow = 32, ChromaWorkBytesPerRow = 16;
    private const int FirstTokenBlockCount = 25;
    private const int LumaCoefficientOffset = 0, BlueCoefficientOffset = 256, RedCoefficientOffset = 320;
    private const byte AboveEdgeValue = 127, LeftEdgeValue = 129;

    private sealed class MacroblockState
    {
        public readonly int[] Coefficients = new int[16 * 24];
        public readonly int[] BlockCodes = new int[24];
        public readonly int[] SubblockModes = new int[16];
        public int SegmentId, LumaMode, ChromaMode;
        public bool Skip;
    }

    private sealed class ContextRow(int macroblocksWide)
    {
        public readonly byte[] AboveNonZero = new byte[macroblocksWide * 9];
        public readonly byte[] LeftNonZero = new byte[9];
        public readonly int[] AboveModes = new int[macroblocksWide * 4];
        public readonly int[] LeftModes = new int[4];
    }

    private static void DecodeMacroblocks(BoolDecoder bits, BoolDecoder[] tokenPartitions, LossyHeader header, LossyFrame frame)
    {
        SegmentQuantizers quantizers = BuildQuantizers(header);
        var contexts = new ContextRow(frame.MacroblocksWide);
        var macroblock = new MacroblockState();
        var lumaWork = new byte[WorkBytesPerRow * 17];
        var blueWork = new byte[ChromaWorkBytesPerRow * 9];
        var redWork = new byte[ChromaWorkBytesPerRow * 9];
        FilterTable filterTable = BuildFilterTable(header);
        for (int row = 0; row < frame.MacroblocksHigh; row++)
        {
            BoolDecoder tokens = tokenPartitions[row % tokenPartitions.Length];
            Array.Clear(contexts.LeftNonZero);
            Array.Fill(contexts.LeftModes, 0);
            for (int column = 0; column < frame.MacroblocksWide; column++)
            {
                ReadMacroblockModes(bits, header, contexts, macroblock, column);
                bool hasCoefficients = false;
                if (!macroblock.Skip) hasCoefficients = ReadResiduals(tokens, header, quantizers, contexts, macroblock, column);
                else ClearResidualContexts(contexts, macroblock, column);
                Reconstruct(frame, macroblock, lumaWork, blueWork, redWork, column, row);
                bool subblocks = macroblock.LumaMode == LumaSubblockPrediction;
                MacroblockFilter strength = filterTable.Strengths[macroblock.SegmentId, subblocks ? 1 : 0];
                strength.Inner |= hasCoefficients;
                frame.Filters[row * frame.MacroblocksWide + column] = strength;
            }
        }
    }

    private sealed record FilterTable(MacroblockFilter[,] Strengths);

    private static FilterTable BuildFilterTable(LossyHeader header)
    {
        var strengths = new MacroblockFilter[SegmentCount, 2];
        for (int segment = 0; segment < SegmentCount; segment++)
        {
            strengths[segment, 0] = FilterStrength(header, segment, false);
            strengths[segment, 1] = FilterStrength(header, segment, true);
        }
        return new FilterTable(strengths);
    }

    private static int ImpliedSubblockMode(int lumaMode) => lumaMode switch
    {
        LumaVerticalPrediction => 2,
        LumaHorizontalPrediction => 3,
        LumaTrueMotionPrediction => 1,
        _ => 0,
    };

    private static void ReadMacroblockModes(BoolDecoder bits, LossyHeader header, ContextRow contexts, MacroblockState macroblock, int column)
    {
        macroblock.SegmentId = header.UpdateSegmentMap ? bits.ReadTree(SegmentTree, header.SegmentProbabilities, 0) : 0;
        macroblock.Skip = header.UseSkipProbability && bits.ReadBool(header.SkipProbability) == 1;
        macroblock.LumaMode = bits.ReadTree(KeyframeLumaModeTree, KeyframeLumaModeProbabilities, 0);
        if (macroblock.LumaMode == LumaSubblockPrediction)
        {
            for (int index = 0; index < 16; index++)
            {
                int above = index < 4 ? contexts.AboveModes[column * 4 + index] : macroblock.SubblockModes[index - 4];
                int left = (index & 3) == 0 ? contexts.LeftModes[index >> 2] : macroblock.SubblockModes[index - 1];
                int mode = bits.ReadTree(KeyframeSubblockModeTree, KeyframeSubblockModeProbabilities, (above * SubblockModeCount + left) * SubblockProbabilityCount);
                macroblock.SubblockModes[index] = mode;
            }
        }
        else
        {
            Array.Fill(macroblock.SubblockModes, ImpliedSubblockMode(macroblock.LumaMode));
        }
        for (int index = 0; index < 4; index++)
        {
            contexts.AboveModes[column * 4 + index] = macroblock.SubblockModes[12 + index];
            contexts.LeftModes[index] = macroblock.SubblockModes[index * 4 + 3];
        }
        macroblock.ChromaMode = bits.ReadTree(KeyframeChromaModeTree, KeyframeChromaModeProbabilities, 0);
    }

    private static void ClearResidualContexts(ContextRow contexts, MacroblockState macroblock, int column)
    {
        int above = column * 9;
        Array.Clear(macroblock.Coefficients);
        Array.Clear(macroblock.BlockCodes);
        for (int index = 0; index < 8; index++)
        {
            contexts.AboveNonZero[above + index] = 0;
            contexts.LeftNonZero[index] = 0;
        }
        if (macroblock.LumaMode != LumaSubblockPrediction)
        {
            contexts.AboveNonZero[above + 8] = 0;
            contexts.LeftNonZero[8] = 0;
        }
    }

    /// <summary>Reads every coefficient of the macroblock, dequantized, and says whether any block had one.</summary>
    private static bool ReadResiduals(BoolDecoder bits, LossyHeader header, SegmentQuantizers quantizers, ContextRow contexts, MacroblockState macroblock, int column)
    {
        int segment = macroblock.SegmentId, above = column * 9;
        byte[] probabilities = header.CoefficientProbabilities;
        Array.Clear(macroblock.Coefficients);
        Array.Clear(macroblock.BlockCodes);
        int first = 0, lumaType = BlockTypeLumaWithDc;
        bool hasY2 = macroblock.LumaMode != LumaSubblockPrediction;
        if (hasY2)
        {
            var y2 = new int[16];
            int context = contexts.AboveNonZero[above + 8] + contexts.LeftNonZero[8];
            int count = ReadCoefficients(bits, probabilities, BlockTypeY2, context, 0, quantizers.Y2Dc[segment], quantizers.Y2Ac[segment], y2);
            contexts.AboveNonZero[above + 8] = contexts.LeftNonZero[8] = (byte)(count > 0 ? 1 : 0);
            InverseWalshHadamard(y2, macroblock.Coefficients);
            first = 1;
            lumaType = BlockTypeLumaAfterY2;
        }
        for (int blockY = 0; blockY < 4; blockY++)
        {
            for (int blockX = 0; blockX < 4; blockX++)
            {
                int block = blockY * 4 + blockX;
                int context = contexts.AboveNonZero[above + blockX] + contexts.LeftNonZero[blockY];
                int count = ReadBlock(bits, probabilities, lumaType, context, first, quantizers.LumaDc[segment], quantizers.LumaAc[segment], macroblock, LumaCoefficientOffset + block * 16, block);
                contexts.AboveNonZero[above + blockX] = contexts.LeftNonZero[blockY] = (byte)(count > first ? 1 : 0);
            }
        }
        for (int plane = 0; plane < 2; plane++)
        {
            int offset = plane == 0 ? BlueCoefficientOffset : RedCoefficientOffset, contextStart = 4 + plane * 2;
            for (int blockY = 0; blockY < 2; blockY++)
            {
                for (int blockX = 0; blockX < 2; blockX++)
                {
                    int block = 16 + plane * 4 + blockY * 2 + blockX;
                    int context = contexts.AboveNonZero[above + contextStart + blockX] + contexts.LeftNonZero[contextStart + blockY];
                    int count = ReadBlock(bits, probabilities, BlockTypeChroma, context, 0, quantizers.ChromaDc[segment], quantizers.ChromaAc[segment], macroblock, offset + (blockY * 2 + blockX) * 16, block);
                    contexts.AboveNonZero[above + contextStart + blockX] = contexts.LeftNonZero[contextStart + blockY] = (byte)(count > 0 ? 1 : 0);
                }
            }
        }
        return macroblock.BlockCodes.Any(code => code != 0);
    }

    private static int ReadBlock(
        BoolDecoder bits, byte[] probabilities, int type, int context, int first, int dcStep, int acStep, MacroblockState macroblock, int offset, int block)
    {
        var raster = new int[16];
        Array.Copy(macroblock.Coefficients, offset, raster, 0, 16);
        int count = ReadCoefficients(bits, probabilities, type, context, first, dcStep, acStep, raster);
        Array.Copy(raster, 0, macroblock.Coefficients, offset, 16);
        macroblock.BlockCodes[block] = count > 3 ? 3 : count > 1 ? 2 : raster[0] != 0 ? 1 : 0;
        return count;
    }

    private static int ProbabilityStart(int type, int band, int context) => ((type * CoefficientBandCount + band) * ContextCount + context) * TokenProbabilityCount;

    private static int ReadCoefficients(BoolDecoder bits, byte[] probabilities, int type, int context, int first, int dcStep, int acStep, int[] output)
    {
        int position = first, start = ProbabilityStart(type, CoefficientBands[position], context);
        for (; position < 16; position++)
        {
            if (bits.ReadBool(probabilities[start]) == 0) return position;
            while (bits.ReadBool(probabilities[start + 1]) == 0)
            {
                position++;
                if (position == 16) return 16;
                start = ProbabilityStart(type, CoefficientBands[position], 0);
            }
            int magnitude, nextContext;
            if (bits.ReadBool(probabilities[start + 2]) == 0)
            {
                magnitude = 1;
                nextContext = 1;
            }
            else
            {
                magnitude = ReadLargeMagnitude(bits, probabilities, start);
                nextContext = 2;
            }
            int signedValue = bits.ReadBool(ProbabilityHalf) == 1 ? -magnitude : magnitude;
            output[ZigzagOrder[position]] = (short)(signedValue * (position > 0 ? acStep : dcStep));
            if (position < 15) start = ProbabilityStart(type, CoefficientBands[position + 1], nextContext);
        }
        return 16;
    }

    private static int ReadLargeMagnitude(BoolDecoder bits, byte[] probabilities, int start)
    {
        int token = bits.ReadTree(TokenTree, probabilities, start, 6);
        if (token < 5) return token;
        int category = token - 5, extra = 0;
        for (int index = 0; index < ExtraBitRowStride && ExtraBitProbabilities[category * ExtraBitRowStride + index] != 0; index++)
            extra = extra << 1 | bits.ReadBool(ExtraBitProbabilities[category * ExtraBitRowStride + index]);
        return ExtraBitBase[category] + extra;
    }

    private static void InverseWalshHadamard(int[] input, int[] coefficients)
    {
        var temporary = new int[16];
        for (int index = 0; index < 4; index++)
        {
            int a0 = input[index] + input[12 + index], a1 = input[4 + index] + input[8 + index];
            int a2 = input[4 + index] - input[8 + index], a3 = input[index] - input[12 + index];
            temporary[index] = a0 + a1;
            temporary[8 + index] = a0 - a1;
            temporary[4 + index] = a3 + a2;
            temporary[12 + index] = a3 - a2;
        }
        for (int row = 0; row < 4; row++)
        {
            int dc = temporary[row * 4] + 3;
            int a0 = dc + temporary[row * 4 + 3], a1 = temporary[row * 4 + 1] + temporary[row * 4 + 2];
            int a2 = temporary[row * 4 + 1] - temporary[row * 4 + 2], a3 = dc - temporary[row * 4 + 3];
            coefficients[(row * 4 + 0) * 16] = (short)(a0 + a1 >> 3);
            coefficients[(row * 4 + 1) * 16] = (short)(a3 + a2 >> 3);
            coefficients[(row * 4 + 2) * 16] = (short)(a0 - a1 >> 3);
            coefficients[(row * 4 + 3) * 16] = (short)(a3 - a2 >> 3);
        }
    }
}
