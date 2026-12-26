namespace Resonite.Assets.Values;

// No padding: CompositeCodec reads, writes and names every composite through one code path.
public interface IComposite<TSelf, TComponent>
    where TSelf : unmanaged, IComposite<TSelf, TComponent>
    where TComponent : unmanaged
{
    static abstract CompositeLayout Layout { get; }
}

public sealed record CompositeLayout(string[] Names, bool HasJsonForm)
{
    public static readonly CompositeLayout Xy = new(["x", "y"], true);
    public static readonly CompositeLayout Xyz = new(["x", "y", "z"], true);
    public static readonly CompositeLayout Xyzw = new(["x", "y", "z", "w"], true);
    public static readonly CompositeLayout Rgba = new(["r", "g", "b", "a"], true);

    // Elements.Core matrices have no JSON constructor, so System.Text.Json cannot read them from AnimJ.
    public static readonly CompositeLayout Matrix2 = MatrixOf(2);
    public static readonly CompositeLayout Matrix3 = MatrixOf(3);
    public static readonly CompositeLayout Matrix4 = MatrixOf(4);

    private static CompositeLayout MatrixOf(int size) => new(
        [.. Enumerable.Range(0, size * size).Select(index => $"m{index / size}{index % size}")], false);
}

public readonly record struct Bool2(bool X, bool Y) : IComposite<Bool2, bool> { public static CompositeLayout Layout => CompositeLayout.Xy; }
public readonly record struct Bool3(bool X, bool Y, bool Z) : IComposite<Bool3, bool> { public static CompositeLayout Layout => CompositeLayout.Xyz; }
public readonly record struct Bool4(bool X, bool Y, bool Z, bool W) : IComposite<Bool4, bool> { public static CompositeLayout Layout => CompositeLayout.Xyzw; }

public readonly record struct Int2(int X, int Y) : IComposite<Int2, int> { public static CompositeLayout Layout => CompositeLayout.Xy; }
public readonly record struct Int3(int X, int Y, int Z) : IComposite<Int3, int> { public static CompositeLayout Layout => CompositeLayout.Xyz; }
public readonly record struct Int4(int X, int Y, int Z, int W) : IComposite<Int4, int> { public static CompositeLayout Layout => CompositeLayout.Xyzw; }

public readonly record struct UInt2(uint X, uint Y) : IComposite<UInt2, uint> { public static CompositeLayout Layout => CompositeLayout.Xy; }
public readonly record struct UInt3(uint X, uint Y, uint Z) : IComposite<UInt3, uint> { public static CompositeLayout Layout => CompositeLayout.Xyz; }
public readonly record struct UInt4(uint X, uint Y, uint Z, uint W) : IComposite<UInt4, uint> { public static CompositeLayout Layout => CompositeLayout.Xyzw; }

public readonly record struct Long2(long X, long Y) : IComposite<Long2, long> { public static CompositeLayout Layout => CompositeLayout.Xy; }
public readonly record struct Long3(long X, long Y, long Z) : IComposite<Long3, long> { public static CompositeLayout Layout => CompositeLayout.Xyz; }
public readonly record struct Long4(long X, long Y, long Z, long W) : IComposite<Long4, long> { public static CompositeLayout Layout => CompositeLayout.Xyzw; }

public readonly record struct Float2(float X, float Y) : IComposite<Float2, float> { public static CompositeLayout Layout => CompositeLayout.Xy; }
public readonly partial record struct Float3(float X, float Y, float Z) : IComposite<Float3, float> { public static CompositeLayout Layout => CompositeLayout.Xyz; }
public readonly record struct Float4(float X, float Y, float Z, float W) : IComposite<Float4, float> { public static CompositeLayout Layout => CompositeLayout.Xyzw; }
public readonly partial record struct FloatQ(float X, float Y, float Z, float W) : IComposite<FloatQ, float>
{
    public static readonly FloatQ Identity = new(0, 0, 0, 1);
    public static CompositeLayout Layout => CompositeLayout.Xyzw;
}

public readonly record struct Double2(double X, double Y) : IComposite<Double2, double> { public static CompositeLayout Layout => CompositeLayout.Xy; }
public readonly partial record struct Double3(double X, double Y, double Z) : IComposite<Double3, double> { public static CompositeLayout Layout => CompositeLayout.Xyz; }
public readonly record struct Double4(double X, double Y, double Z, double W) : IComposite<Double4, double> { public static CompositeLayout Layout => CompositeLayout.Xyzw; }
public readonly partial record struct DoubleQ(double X, double Y, double Z, double W) : IComposite<DoubleQ, double>
{
    public static readonly DoubleQ Identity = new(0, 0, 0, 1);
    public static CompositeLayout Layout => CompositeLayout.Xyzw;
}

public readonly record struct Color(float R, float G, float B, float A) : IComposite<Color, float> { public static CompositeLayout Layout => CompositeLayout.Rgba; }
public readonly partial record struct Color32(byte R, byte G, byte B, byte A) : IComposite<Color32, byte> { public static CompositeLayout Layout => CompositeLayout.Rgba; }

// Row-major: M01 is row 0, column 1, the order Elements.Core writes them in.
public readonly record struct Float2x2(float M00, float M01, float M10, float M11) : IComposite<Float2x2, float>
{
    public static CompositeLayout Layout => CompositeLayout.Matrix2;
}

public readonly record struct Float3x3(
    float M00, float M01, float M02,
    float M10, float M11, float M12,
    float M20, float M21, float M22) : IComposite<Float3x3, float>
{
    public static CompositeLayout Layout => CompositeLayout.Matrix3;
}

public readonly record struct Float4x4(
    float M00, float M01, float M02, float M03,
    float M10, float M11, float M12, float M13,
    float M20, float M21, float M22, float M23,
    float M30, float M31, float M32, float M33) : IComposite<Float4x4, float>
{
    public static readonly Float4x4 Identity = new(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
    public static CompositeLayout Layout => CompositeLayout.Matrix4;
}

public readonly record struct Double2x2(double M00, double M01, double M10, double M11) : IComposite<Double2x2, double>
{
    public static CompositeLayout Layout => CompositeLayout.Matrix2;
}

public readonly record struct Double3x3(
    double M00, double M01, double M02,
    double M10, double M11, double M12,
    double M20, double M21, double M22) : IComposite<Double3x3, double>
{
    public static CompositeLayout Layout => CompositeLayout.Matrix3;
}

public readonly partial record struct Double4x4(
    double M00, double M01, double M02, double M03,
    double M10, double M11, double M12, double M13,
    double M20, double M21, double M22, double M23,
    double M30, double M31, double M32, double M33) : IComposite<Double4x4, double>
{
    public static CompositeLayout Layout => CompositeLayout.Matrix4;
}
