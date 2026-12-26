using System.Text;
using Resonite.Assets.Gltf;
using Resonite.Assets.Values;

namespace Resonite.Assets.Tests;

public class ValueMathTests
{
    private static readonly DoubleQ Turn = DoubleQ.AxisAngleRadians(new Double3(1, 2, 3), 0.7);
    private static readonly Double4x4 Placed = Double4x4.Trs(new Double3(1, -2, 3), Turn, new Double3(-2, 3, 4));

    private static void Close(Double4x4 expected, Double4x4 actual)
    {
        for (int i = 0; i < 16; i++)
            Assert.Equal(expected[i / 4, i % 4], actual[i / 4, i % 4], 1e-12);
    }

    [Fact]
    public void A_mirrored_transform_decomposes_to_the_parts_that_built_it()
    {
        Placed.Decompose(out Double3 position, out DoubleQ rotation, out Double3 scale, out double shear);

        Assert.Equal(new Double3(1, -2, 3), position);
        Assert.Equal(-2, scale.X, 1e-12);
        Assert.Equal(4, scale.Z, 1e-12);
        Assert.True(shear < 1e-12);
        Close(Placed, Double4x4.Trs(position, rotation, scale));
    }

    [Fact]
    public void Shear_and_a_flattened_axis_are_reported()
    {
        (Double4x4.Identity with { M01 = 1 }).Decompose(out _, out _, out _, out double sheared);
        (Double4x4.Identity with { M11 = 0 }).Decompose(out _, out _, out _, out double flattened);

        Assert.Equal(Math.Sqrt(0.5), sheared, 1e-12);
        Assert.Equal(double.PositiveInfinity, flattened);
    }

    [Fact]
    public void Both_inverses_undo_the_matrix_and_refuse_a_singular_one()
    {
        Assert.True(Placed.TryInvert(out Double4x4 full));
        Assert.True(Placed.TryAffineInverseFast(out Double4x4 affine));
        Close(Double4x4.Identity, Placed * full);
        Close(Double4x4.Identity, Placed * affine);
        Assert.False((Double4x4.Identity with { M22 = 0 }).TryInvert(out _));
        Assert.False((Double4x4.Identity with { M22 = 0 }).TryAffineInverseFast(out _));
    }

    [Fact]
    public void Look_rotation_and_from_to_turn_the_axis_onto_the_target()
    {
        var target = new Double3(0, 5, 0);
        foreach (DoubleQ turn in new[] { DoubleQ.LookRotation(target, Double3.Up), DoubleQ.FromToRotation(Double3.Forward, Double3.Up) })
            Assert.True((turn * Double3.Forward - Double3.Up).Magnitude() < 1e-12);
        Assert.True((DoubleQ.FromToRotation(Double3.Up, -Double3.Up) * Double3.Up + Double3.Up).Magnitude() < 1e-12);
    }

    [Fact]
    public void The_X_mirror_flips_the_handedness_and_keeps_a_zero_positive()
    {
        Float3 position = new Float3(0, 2, 3).MirrorX();
        FloatQ rotation = new FloatQ(0.5f, 0, 0, 0.5f).MirrorX();

        Assert.False(float.IsNegative(position.X));
        Assert.False(float.IsNegative(rotation.Y));
        Assert.False(double.IsNegative(new Double3(0, 2, 3).MirrorX().X));
        Assert.Equal(new DoubleQ(1, -2, -3, 4), new DoubleQ(1, 2, 3, 4).MirrorX());
    }

    [Theory]
    [InlineData("#f80", 255, 136, 0, 255)]
    [InlineData(" 11223344 ", 17, 34, 51, 68)]
    public void A_hex_colour_parses(string text, byte r, byte g, byte b, byte a)
    {
        Assert.True(Color32.TryParseHex(text, out Color32 color));
        Assert.Equal(new Color32(r, g, b, a), color);
    }

    [Theory]
    [InlineData("")]
    [InlineData("#12345")]
    [InlineData("#ggg")]
    public void Other_text_is_no_hex_colour(string text) => Assert.False(Color32.TryParseHex(text, out _));

    [Fact]
    public void A_glb_container_reads_back()
    {
        byte[] glb = GltfFile.GlbContainer(Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"2.0\"}}"), [1, 2, 3]);

        Assert.Equal(0, glb.Length % 4);
        Assert.Equal(glb.Length, BitConverter.ToInt32(glb, 8));
        Assert.Equal(new byte[] { 1, 2, 3, 0 }, glb[^4..]);
    }

    [Fact]
    public void The_maths_members_leave_the_text_of_a_value_alone()
    {
        Assert.Equal("Double3 { X = 1, Y = 2, Z = 3 }", new Double3(1, 2, 3).ToString());
        Assert.Equal("DoubleQ { X = 0, Y = 0, Z = 0, W = 1 }", DoubleQ.Identity.ToString());
    }
}
