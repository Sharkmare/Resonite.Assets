using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Resonite.Assets.Textures;

public static partial class JpegFormat
{
    private const int ScaleBits = 16;
    private const int OneHalf = 1 << (ScaleBits - 1);

    /// <summary>The AAN butterfly constants, shared by the scalar and vector transforms so both compute the same.</summary>
    private const float SquareRootOfTwo = 1.414213562f;
    private const float OddRotation = 1.847759065f;
    private const float OddRotationLow = 1.082392200f;
    private const float OddRotationHigh = -2.613125930f;

    /// <summary>The Arai, Agui and Nakajima IDCT scale factors: 1 for frequency 0, cos(k pi / 16) * sqrt(2) above.</summary>
    private static readonly float[] AanScale = Enumerable.Range(0, 8)
        .Select(frequency => frequency == 0 ? 1f : (float)(Math.Cos(frequency * Math.PI / 16) * Math.Sqrt(2))).ToArray();

    /// <summary>YCbCr to RGB as JFIF defines it, in libjpeg's 16-bit fixed point so each term rounds to nearest.</summary>
    private static readonly int[] RedFromCr = ColourTable(1.40200, OneHalf);
    private static readonly int[] BlueFromCb = ColourTable(1.77200, OneHalf);
    private static readonly int[] GreenFromCr = Enumerable.Range(0, 256).Select(value => -Fixed(0.71414) * (value - 128)).ToArray();
    private static readonly int[] GreenFromCb = Enumerable.Range(0, 256).Select(value => -Fixed(0.34414) * (value - 128) + OneHalf).ToArray();

    internal static void YCbCrToRgb(int luma, int blue, int red, Span<byte> rgb) =>
        YCbCrRowToRgb([(byte)luma], [(byte)blue], [(byte)red], rgb);

    /// <summary>One row of the decoder's colour conversion, each span holding at least the luma row's pixels.</summary>
    internal static void YCbCrRowToRgb(ReadOnlySpan<byte> luma, ReadOnlySpan<byte> blue, ReadOnlySpan<byte> red, Span<byte> rgb)
    {
        int width = luma.Length;
        if (blue.Length < width || red.Length < width || rgb.Length < width * 3) throw new ArgumentException("A colour row is shorter than the luma row.");
        ref byte lumaAt = ref MemoryMarshal.GetReference(luma);
        ref byte blueAt = ref MemoryMarshal.GetReference(blue);
        ref byte redAt = ref MemoryMarshal.GetReference(red);
        ref byte output = ref MemoryMarshal.GetReference(rgb);
        ref int redFromCr = ref MemoryMarshal.GetArrayDataReference(RedFromCr);
        ref int blueFromCb = ref MemoryMarshal.GetArrayDataReference(BlueFromCb);
        ref int greenFromCr = ref MemoryMarshal.GetArrayDataReference(GreenFromCr);
        ref int greenFromCb = ref MemoryMarshal.GetArrayDataReference(GreenFromCb);
        for (int x = 0; x < width; x++)
        {
            int y = Unsafe.Add(ref lumaAt, x), cb = Unsafe.Add(ref blueAt, x), cr = Unsafe.Add(ref redAt, x);
            ref byte pixel = ref Unsafe.Add(ref output, x * 3);
            pixel = Clamp(y + Unsafe.Add(ref redFromCr, cr));
            Unsafe.Add(ref pixel, 1) = Clamp(y + ((Unsafe.Add(ref greenFromCb, cb) + Unsafe.Add(ref greenFromCr, cr)) >> ScaleBits));
            Unsafe.Add(ref pixel, 2) = Clamp(y + Unsafe.Add(ref blueFromCb, cb));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clamp(int value) => (uint)value <= 255 ? (byte)value : value < 0 ? (byte)0 : (byte)255;

    private static int Fixed(double value) => (int)(value * (1 << ScaleBits) + 0.5);

    private static int[] ColourTable(double factor, int rounding) =>
        Enumerable.Range(0, 256).Select(value => (Fixed(factor) * (value - 128) + rounding) >> ScaleBits).ToArray();

    private sealed partial class Decoder
    {
        private PixelImage Reconstruct(JpegColourTransform transform)
        {
            var planes = new byte[_components.Length][];
            for (int index = 0; index < _components.Length; index++) planes[index] = InverseTransform(_components[index]);
            var layout = _components.Length == 1 ? PixelLayout.Gray : PixelLayout.Rgb;
            var image = new PixelImage(_width, _height, layout, 8);
            if (_components.Length == 1)
            {
                Component gray = _components[0];
                int stride = gray.BlocksWide * 8;
                for (int y = 0; y < _height; y++) planes[0].AsSpan(y * stride, _width).CopyTo(image.Samples.AsSpan(y * _width, _width));
                return image;
            }
            // Upsampled a row at a time into these, so no component is ever held at the full image size.
            var rowBuffers = new byte[3][];
            for (int index = 0; index < 3; index++) rowBuffers[index] = new byte[_width];
            byte[] target = image.Samples;
            for (int y = 0; y < _height; y++)
            {
                ReadOnlySpan<byte> first = UpsampleRow(_components[0], planes[0], y, rowBuffers[0]);
                ReadOnlySpan<byte> second = UpsampleRow(_components[1], planes[1], y, rowBuffers[1]);
                ReadOnlySpan<byte> third = UpsampleRow(_components[2], planes[2], y, rowBuffers[2]);
                Span<byte> output = target.AsSpan(y * _width * 3, _width * 3);
                if (transform == JpegColourTransform.Rgb)
                {
                    for (int x = 0; x < _width; x++)
                    {
                        output[x * 3] = first[x];
                        output[x * 3 + 1] = second[x];
                        output[x * 3 + 2] = third[x];
                    }
                }
                else
                {
                    YCbCrRowToRgb(first, second, third, output);
                }
            }
            return image;
        }

        private static byte[] InverseTransform(Component component)
        {
            int stride = component.BlocksWide * 8;
            var plane = new byte[stride * component.BlocksHigh * 8];
            float[] scaled = ScaledQuant(component.LatchedQuant ?? new ushort[BlockSize]);
            Span<float> workspace = stackalloc float[BlockSize];
            for (int blockY = 0; blockY < component.BlocksHigh; blockY++)
            {
                for (int blockX = 0; blockX < component.BlocksWide; blockX++)
                {
                    ReadOnlySpan<short> block = component.Coefficients.AsSpan((blockY * component.BlocksPerLine + blockX) * BlockSize, BlockSize);
                    Span<byte> output = plane.AsSpan(blockY * 8 * stride + blockX * 8);
                    if (VectorTransformAvailable) InverseDctVector(block, scaled, output, stride);
                    else InverseDct(block, scaled, workspace, output, stride);
                }
            }
            return plane;
        }

        /// <summary>libjpeg's fancy upsampling for 2x1, 1x2 and 2x2, with other ratios and the edges repeating samples.</summary>
        private ReadOnlySpan<byte> UpsampleRow(Component component, byte[] plane, int y, byte[] output)
        {
            int stride = component.BlocksWide * 8;
            int ratioX = _maxHorizontal / component.Horizontal, ratioY = _maxVertical / component.Vertical;
            int lastColumn = component.SampleWidth - 1, lastRow = component.SampleHeight - 1;
            int sourceRow = y / ratioY;
            int row = sourceRow * stride;
            if (ratioX == 1 && ratioY == 1) return plane.AsSpan(row, _width);
            if (ratioX == 2 && ratioY == 1)
            {
                for (int x = 0; x < _width; x++)
                {
                    int column = x >> 1;
                    int here = plane[row + column] * 3;
                    output[x] = (x & 1) == 0
                        ? (byte)((here + plane[row + Math.Max(column - 1, 0)] + 1) >> 2)
                        : (byte)((here + plane[row + Math.Min(column + 1, lastColumn)] + 2) >> 2);
                }
                return output;
            }
            if (ratioX == 1 && ratioY == 2)
            {
                bool upper = (y & 1) == 0;
                int neighbour = (upper ? Math.Max(sourceRow - 1, 0) : Math.Min(sourceRow + 1, lastRow)) * stride;
                int bias = upper ? 1 : 2;
                for (int x = 0; x < _width; x++) output[x] = (byte)((plane[row + x] * 3 + plane[neighbour + x] + bias) >> 2);
                return output;
            }
            if (ratioX == 2 && ratioY == 2)
            {
                bool upper = (y & 1) == 0;
                int neighbour = (upper ? Math.Max(sourceRow - 1, 0) : Math.Min(sourceRow + 1, lastRow)) * stride;
                for (int x = 0; x < _width; x++)
                {
                    int column = x >> 1;
                    int here = plane[row + column] * 3 + plane[neighbour + column];
                    if ((x & 1) == 0)
                    {
                        int left = Math.Max(column - 1, 0);
                        output[x] = (byte)((here * 3 + plane[row + left] * 3 + plane[neighbour + left] + 8) >> 4);
                    }
                    else
                    {
                        int right = Math.Min(column + 1, lastColumn);
                        output[x] = (byte)((here * 3 + plane[row + right] * 3 + plane[neighbour + right] + 7) >> 4);
                    }
                }
                return output;
            }
            for (int x = 0; x < _width; x++) output[x] = plane[row + x / ratioX];
            return output;
        }
    }

    private static float[] ScaledQuant(ReadOnlySpan<ushort> quant)
    {
        var scaled = new float[BlockSize];
        for (int row = 0; row < 8; row++)
        {
            for (int column = 0; column < 8; column++) scaled[row * 8 + column] = quant[row * 8 + column] * AanScale[row] * AanScale[column] / 8f;
        }
        return scaled;
    }

    internal static bool VectorTransformAvailable => Avx2.IsSupported;

    /// <summary>Test entry: one block through dequantisation and the chosen inverse DCT.</summary>
    internal static void TransformBlock(ReadOnlySpan<short> coefficients, ReadOnlySpan<ushort> quant, Span<byte> output, int stride, bool vectorised)
    {
        float[] scaled = ScaledQuant(quant);
        if (vectorised) InverseDctVector(coefficients, scaled, output, stride);
        else InverseDct(coefficients, scaled, stackalloc float[BlockSize], output, stride);
    }

    /// <summary>libjpeg's jidctflt, with the AAN scale and the 1/8 folded into the table.</summary>
    private static void InverseDct(ReadOnlySpan<short> coefficients, float[] scaled, Span<float> workspace, Span<byte> output, int stride)
    {
        for (int column = 0; column < 8; column++)
        {
            float in0 = coefficients[column] * scaled[column];
            if (coefficients[8 + column] == 0 && coefficients[16 + column] == 0 && coefficients[24 + column] == 0 && coefficients[32 + column] == 0 &&
                coefficients[40 + column] == 0 && coefficients[48 + column] == 0 && coefficients[56 + column] == 0)
            {
                for (int row = 0; row < 8; row++) workspace[row * 8 + column] = in0;
                continue;
            }
            Butterfly(
                in0,
                coefficients[8 + column] * scaled[8 + column],
                coefficients[16 + column] * scaled[16 + column],
                coefficients[24 + column] * scaled[24 + column],
                coefficients[32 + column] * scaled[32 + column],
                coefficients[40 + column] * scaled[40 + column],
                coefficients[48 + column] * scaled[48 + column],
                coefficients[56 + column] * scaled[56 + column],
                workspace, column, 8);
        }
        Span<float> rowOutput = stackalloc float[8];
        for (int row = 0; row < 8; row++)
        {
            int at = row * 8;
            Butterfly(workspace[at], workspace[at + 1], workspace[at + 2], workspace[at + 3], workspace[at + 4], workspace[at + 5], workspace[at + 6], workspace[at + 7], rowOutput, 0, 1);
            Span<byte> line = output.Slice(row * stride, 8);
            for (int column = 0; column < 8; column++)
            {
                float value = rowOutput[column] + 128.5f;
                line[column] = value <= 0f ? (byte)0 : value >= 255f ? (byte)255 : (byte)(int)value;
            }
        }
    }

    /// <summary>One 8-point inverse DCT on inputs already scaled by the AAN factors.</summary>
    private static void Butterfly(float in0, float in1, float in2, float in3, float in4, float in5, float in6, float in7, Span<float> output, int start, int step)
    {
        float even10 = in0 + in4, even11 = in0 - in4;
        float even13 = in2 + in6;
        float even12 = (in2 - in6) * SquareRootOfTwo - even13;
        float even0 = even10 + even13, even3 = even10 - even13;
        float even1 = even11 + even12, even2 = even11 - even12;

        float z13 = in5 + in3, z10 = in5 - in3, z11 = in1 + in7, z12 = in1 - in7;
        float odd7 = z11 + z13;
        float odd11 = (z11 - z13) * SquareRootOfTwo;
        float z5 = (z10 + z12) * OddRotation;
        float odd10 = OddRotationLow * z12 - z5;
        float odd12 = OddRotationHigh * z10 + z5;
        float odd6 = odd12 - odd7;
        float odd5 = odd11 - odd6;
        float odd4 = odd10 + odd5;

        output[start] = even0 + odd7;
        output[start + 7 * step] = even0 - odd7;
        output[start + step] = even1 + odd6;
        output[start + 6 * step] = even1 - odd6;
        output[start + 2 * step] = even2 + odd5;
        output[start + 5 * step] = even2 - odd5;
        output[start + 4 * step] = even3 + odd4;
        output[start + 3 * step] = even3 - odd4;
    }

    /// <summary>Same operations in the same order with no fused multiply-add, so the bytes equal the scalar ones.</summary>
    private static void InverseDctVector(ReadOnlySpan<short> coefficients, float[] scaled, Span<byte> output, int stride)
    {
        if (coefficients.Length < BlockSize || scaled.Length < BlockSize || output.Length < 7 * stride + 8)
            throw new ArgumentException("A block, its table or its output is too short.");
        ref short coefficient = ref MemoryMarshal.GetReference(coefficients);
        ref float scale = ref MemoryMarshal.GetArrayDataReference(scaled);
        Vector256<float> r0 = Dequantise(ref coefficient, ref scale, 0), r1 = Dequantise(ref coefficient, ref scale, 1);
        Vector256<float> r2 = Dequantise(ref coefficient, ref scale, 2), r3 = Dequantise(ref coefficient, ref scale, 3);
        Vector256<float> r4 = Dequantise(ref coefficient, ref scale, 4), r5 = Dequantise(ref coefficient, ref scale, 5);
        Vector256<float> r6 = Dequantise(ref coefficient, ref scale, 6), r7 = Dequantise(ref coefficient, ref scale, 7);
        Butterfly(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Butterfly(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        ref byte target = ref MemoryMarshal.GetReference(output);
        StoreRows(r0, r1, ref target, 0, stride);
        StoreRows(r2, r3, ref target, 2, stride);
        StoreRows(r4, r5, ref target, 4, stride);
        StoreRows(r6, r7, ref target, 6, stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Dequantise(ref short coefficient, ref float scale, int row) =>
        Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref coefficient, (nuint)(row * 8))))
        * Vector256.LoadUnsafe(ref scale, (nuint)(row * 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRows(Vector256<float> upper, Vector256<float> lower, ref byte target, int row, int stride)
    {
        Vector256<float> bias = Vector256.Create(128.5f), floor = Vector256<float>.Zero, ceiling = Vector256.Create(255f);
        Vector256<int> upperSamples = Avx.ConvertToVector256Int32WithTruncation(Vector256.Min(Vector256.Max(upper + bias, floor), ceiling));
        Vector256<int> lowerSamples = Avx.ConvertToVector256Int32WithTruncation(Vector256.Min(Vector256.Max(lower + bias, floor), ceiling));
        Vector256<ushort> pair = Vector256.Narrow(upperSamples.AsUInt32(), lowerSamples.AsUInt32());
        Vector128<byte> bytes = Vector256.Narrow(pair, pair).GetLower();
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, row * stride), bytes.AsUInt64().GetElement(0));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, (row + 1) * stride), bytes.AsUInt64().GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(
        ref Vector256<float> in0, ref Vector256<float> in1, ref Vector256<float> in2, ref Vector256<float> in3,
        ref Vector256<float> in4, ref Vector256<float> in5, ref Vector256<float> in6, ref Vector256<float> in7)
    {
        Vector256<float> even10 = in0 + in4, even11 = in0 - in4;
        Vector256<float> even13 = in2 + in6;
        Vector256<float> even12 = (in2 - in6) * SquareRootOfTwo - even13;
        Vector256<float> even0 = even10 + even13, even3 = even10 - even13;
        Vector256<float> even1 = even11 + even12, even2 = even11 - even12;

        Vector256<float> z13 = in5 + in3, z10 = in5 - in3, z11 = in1 + in7, z12 = in1 - in7;
        Vector256<float> odd7 = z11 + z13;
        Vector256<float> odd11 = (z11 - z13) * SquareRootOfTwo;
        Vector256<float> z5 = (z10 + z12) * OddRotation;
        Vector256<float> odd10 = z12 * OddRotationLow - z5;
        Vector256<float> odd12 = z10 * OddRotationHigh + z5;
        Vector256<float> odd6 = odd12 - odd7;
        Vector256<float> odd5 = odd11 - odd6;
        Vector256<float> odd4 = odd10 + odd5;

        in0 = even0 + odd7;
        in7 = even0 - odd7;
        in1 = even1 + odd6;
        in6 = even1 - odd6;
        in2 = even2 + odd5;
        in5 = even2 - odd5;
        in4 = even3 + odd4;
        in3 = even3 - odd4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(
        ref Vector256<float> r0, ref Vector256<float> r1, ref Vector256<float> r2, ref Vector256<float> r3,
        ref Vector256<float> r4, ref Vector256<float> r5, ref Vector256<float> r6, ref Vector256<float> r7)
    {
        Vector256<float> t0 = Avx.UnpackLow(r0, r1), t1 = Avx.UnpackHigh(r0, r1);
        Vector256<float> t2 = Avx.UnpackLow(r2, r3), t3 = Avx.UnpackHigh(r2, r3);
        Vector256<float> t4 = Avx.UnpackLow(r4, r5), t5 = Avx.UnpackHigh(r4, r5);
        Vector256<float> t6 = Avx.UnpackLow(r6, r7), t7 = Avx.UnpackHigh(r6, r7);
        Vector256<float> s0 = Avx.Shuffle(t0, t2, 0x44), s1 = Avx.Shuffle(t0, t2, 0xEE);
        Vector256<float> s2 = Avx.Shuffle(t1, t3, 0x44), s3 = Avx.Shuffle(t1, t3, 0xEE);
        Vector256<float> s4 = Avx.Shuffle(t4, t6, 0x44), s5 = Avx.Shuffle(t4, t6, 0xEE);
        Vector256<float> s6 = Avx.Shuffle(t5, t7, 0x44), s7 = Avx.Shuffle(t5, t7, 0xEE);
        r0 = Avx.Permute2x128(s0, s4, 0x20);
        r1 = Avx.Permute2x128(s1, s5, 0x20);
        r2 = Avx.Permute2x128(s2, s6, 0x20);
        r3 = Avx.Permute2x128(s3, s7, 0x20);
        r4 = Avx.Permute2x128(s0, s4, 0x31);
        r5 = Avx.Permute2x128(s1, s5, 0x31);
        r6 = Avx.Permute2x128(s2, s6, 0x31);
        r7 = Avx.Permute2x128(s3, s7, 0x31);
    }
}
