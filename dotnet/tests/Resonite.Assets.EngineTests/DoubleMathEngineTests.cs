#if ENGINE
using Elements.Core;
using Resonite.Assets.Values;

namespace Resonite.Assets.EngineTests;

/// <summary>The double-precision maths against Elements.Core's double4x4 and doubleQ.</summary>
public class DoubleMathEngineTests
{
    private const int Runs = 20_000;
    private const double Rounding = 1e-9;

    private static double Number(Random random) => random.Next(10) switch
    {
        0 => 0,
        1 => 1,
        2 => -1,
        _ => (random.NextDouble() - 0.5) * 4,
    };

    private static Double3 Vector(Random random) => new(Number(random), Number(random), Number(random));

    private static DoubleQ Rotation(Random random) => new DoubleQ(Number(random), Number(random), Number(random), random.NextDouble() + 0.01).Normalized();

    private static (Double4x4 Ours, double4x4 Engine) Matrix(Random random, int run)
    {
        double[] m = [.. Enumerable.Range(0, 16).Select(_ => Number(random))];
        if (run % 2 == 0)
            (m[12], m[13], m[14], m[15]) = (0, 0, 0, 1);
        if (run % 5 == 0)
        {
            double step = run % 10 == 0 ? 0 : 1e-12;
            for (int column = 0; column < 4; column++)
                m[4 + column] = m[column] * 2 + step * random.NextDouble();
        }
        return (new Double4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]),
            new double4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]));
    }

    private static double3 Engine(Double3 v) => new(v.X, v.Y, v.Z);

    private static doubleQ Engine(DoubleQ q) => new(q.X, q.Y, q.Z, q.W);

    private static void Same(double3 engine, Double3 ours) => Assert.Equal((engine.x, engine.y, engine.z), (ours.X, ours.Y, ours.Z));

    private static void Same(doubleQ engine, DoubleQ ours) => Assert.Equal((engine.x, engine.y, engine.z, engine.w), (ours.X, ours.Y, ours.Z, ours.W));

    private static void Same(double4x4 engine, Double4x4 ours) => Assert.Equal(
        [engine.m00, engine.m01, engine.m02, engine.m03, engine.m10, engine.m11, engine.m12, engine.m13,
            engine.m20, engine.m21, engine.m22, engine.m23, engine.m30, engine.m31, engine.m32, engine.m33],
        Enumerable.Range(0, 16).Select(i => ours[i / 4, i % 4]));

    private static void Close(doubleQ engine, DoubleQ ours, double tolerance = Rounding)
    {
        double gap = new[] { engine.x - ours.X, engine.y - ours.Y, engine.z - ours.Z, engine.w - ours.W }.Max(Math.Abs);
        Assert.True(gap <= tolerance, $"engine {engine}, ours {ours}");
    }

    [Fact]
    public void The_decomposition_is_the_engines_except_that_a_mirror_stays_on_X()
    {
        var random = new Random(1);
        int mirrored = 0;
        for (int run = 0; run < Runs; run++)
        {
            (Double4x4 ours, double4x4 engine) = Matrix(random, run);
            engine.Decompose(out double3 position, out doubleQ rotation, out double3 scale);
            ours.Decompose(out Double3 ourPosition, out DoubleQ ourRotation, out Double3 ourScale, out _);

            Same(position, ourPosition);
            Same(rotation, ourRotation);
            bool mirror = engine.Determinant3x3 < 0;
            mirrored += mirror ? 1 : 0;
            Same(mirror ? new double3(-scale.x, scale.y, scale.z) : scale, ourScale);
        }
        Assert.True(mirrored > Runs / 4, $"{mirrored} mirrored matrices");
    }

    [Fact]
    public void Both_inverses_are_the_engines_and_a_zero_matrix_reads_as_singular()
    {
        var random = new Random(2);
        int singular = 0;
        for (int run = 0; run < Runs; run++)
        {
            (Double4x4 ours, double4x4 engine) = Matrix(random, run);

            if (ours.TryInvert(out Double4x4 full))
                Same(engine.Inverse, full);
            else
                Same(engine.Inverse, default);

            if (ours.TryAffineInverseFast(out Double4x4 affine))
                Same(engine.AffineInverseFast, affine);
            else
            {
                singular++;
                Same(engine.AffineInverseFast, default);
            }
        }
        Assert.True(singular > 0);
    }

    [Fact]
    public void Quaternion_products_match_the_engine_exactly()
    {
        var random = new Random(3);
        for (int run = 0; run < Runs; run++)
        {
            DoubleQ a = Rotation(random), b = Rotation(random);
            Double3 v = Vector(random);

            Same(Engine(a) * Engine(b), a * b);
            Same(Engine(a) * Engine(v), a * v);
        }
    }

    [Fact]
    public void Rotation_builders_match_the_engine_to_rounding()
    {
        var random = new Random(4);
        for (int run = 0; run < Runs; run++)
        {
            DoubleQ a = Rotation(random), b = Rotation(random);
            Double3 from = Vector(random), to = Vector(random);
            double lerp = random.NextDouble();

            Close(MathX.Slerp(Engine(a), Engine(b), lerp), DoubleQ.Slerp(a, b, lerp));
            // The engine rounds pi to float in both fallbacks, for parallel and for opposite directions.
            Close(doubleQ.LookRotation(Engine(from), Engine(to)), DoubleQ.LookRotation(from, to), 1e-7);
            Close(doubleQ.FromToRotation(Engine(from), Engine(to)), DoubleQ.FromToRotation(from, to), 1e-7);
        }
    }

    [Fact]
    public void Hex_colours_parse_as_the_engine_parses_them()
    {
        var random = new Random(5);
        const string Alphabet = "0123456789abcdefABCDEF #gx-";
        for (int run = 0; run < Runs; run++)
        {
            string text = new([.. Enumerable.Range(0, random.Next(11)).Select(_ => Alphabet[random.Next(Alphabet.Length)])]);
            if (run % 2 == 0)
                text = "#" + new string([.. Enumerable.Range(0, new[] { 3, 4, 6, 8 }[random.Next(4)]).Select(_ => Alphabet[random.Next(22)])]);

            bool engine = color32.FromHexCode(text, out color32 expected);
            bool ours = Color32.TryParseHex(text, out Color32 color);

            Assert.True(engine == ours, $"'{text}': engine {engine}, ours {ours}");
            if (engine)
                Assert.Equal((expected.r, expected.g, expected.b, expected.a), (color.R, color.G, color.B, color.A));
        }
    }
}
#endif
