namespace Resonite.Assets.Values;

public readonly partial record struct Float3
{
    // Subtracting from zero keeps a zero positive.
    public Float3 MirrorX() => new(0f - X, Y, Z);
}

public readonly partial record struct FloatQ
{
    // A rotation seen across the X mirror: diag(-1, 1, 1) on both sides flips y and z.
    public FloatQ MirrorX() => new(X, 0f - Y, 0f - Z, W);
}

public readonly partial record struct Double3
{
    public static readonly Double3 Zero = new(0, 0, 0);
    public static readonly Double3 Right = new(1, 0, 0);
    public static readonly Double3 Up = new(0, 1, 0);
    public static readonly Double3 Forward = new(0, 0, 1);

    public static Double3 From(Float3 value) => new(value.X, value.Y, value.Z);

    public static Double3 operator +(Double3 a, Double3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Double3 operator -(Double3 a, Double3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Double3 operator -(Double3 a) => new(-a.X, -a.Y, -a.Z);
    public static Double3 operator *(Double3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static Double3 operator *(double s, Double3 a) => a * s;

    public double this[int axis] => axis switch { 0 => X, 1 => Y, 2 => Z, _ => throw new ArgumentOutOfRangeException(nameof(axis)) };

    // Methods, not properties: a property would show up in ToString and in the JSON form of the value.
    public double SqrMagnitude() => X * X + Y * Y + Z * Z;
    public double Magnitude()
    {
        double square = SqrMagnitude();
        double largest = Largest();
        // Squares that overflow or underflow are taken of the vector scaled into range.
        return double.IsNormal(square) || !(largest > 0 && double.IsFinite(largest))
            ? Math.Sqrt(square)
            : largest * Math.Sqrt(Over(largest).SqrMagnitude());
    }

    public Double3 Normalized()
    {
        double square = SqrMagnitude();
        if (double.IsNormal(square))
            return this * (1 / Math.Sqrt(square));
        if (this == Zero)
            return Zero;
        double largest = Largest();
        if (!double.IsFinite(largest))
            return this * (1 / largest);
        Double3 scaled = Over(largest);
        return scaled * (1 / Math.Sqrt(scaled.SqrMagnitude()));
    }

    // Itself, or its direction where its length cannot be squared.
    internal Double3 InRange() => double.IsNormal(SqrMagnitude()) || this == Zero ? this : Normalized();

    private double Largest() => Math.Max(Math.Abs(X), Math.Max(Math.Abs(Y), Math.Abs(Z)));
    private Double3 Over(double divisor) => new(X / divisor, Y / divisor, Z / divisor);
    public Double3 MirrorX() => new(0.0 - X, Y, Z);

    public static double Dot(Double3 a, Double3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static Double3 Cross(Double3 a, Double3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static Double3 Min(Double3 a, Double3 b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
    public static Double3 Max(Double3 a, Double3 b) => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
}

// floatQ's formulas, with exact constants where doubleQ rounds to float.
public readonly partial record struct DoubleQ
{
    public DoubleQ Inverted() => new(-X, -Y, -Z, W);
    public DoubleQ Negated() => new(-X, -Y, -Z, -W);

    public DoubleQ Normalized()
    {
        double square = X * X + Y * Y + Z * Z + W * W;
        double largest = Math.Max(Math.Max(Math.Abs(X), Math.Abs(Y)), Math.Max(Math.Abs(Z), Math.Abs(W)));
        if (!double.IsNormal(square) && largest > 0 && double.IsFinite(largest))
            return new DoubleQ(X / largest, Y / largest, Z / largest, W / largest).Normalized();
        double length = Math.Sqrt(square);
        return new(X / length, Y / length, Z / length, W / length);
    }

    public DoubleQ MirrorX() => new(X, 0.0 - Y, 0.0 - Z, W);

    public static DoubleQ operator *(DoubleQ a, DoubleQ b) => new(
        a.X * b.W + b.X * a.W + a.Y * b.Z - a.Z * b.Y,
        a.Y * b.W + b.Y * a.W + a.Z * b.X - a.X * b.Z,
        a.Z * b.W + b.Z * a.W + a.X * b.Y - a.Y * b.X,
        a.W * b.W - (a.X * b.X + a.Y * b.Y + a.Z * b.Z));

    public static Double3 operator *(DoubleQ q, Double3 v)
    {
        double x2 = q.X + q.X, y2 = q.Y + q.Y, z2 = q.Z + q.Z;
        double wx = q.W * x2, wy = q.W * y2, wz = q.W * z2;
        double xx = q.X * x2, xy = q.X * y2, xz = q.X * z2;
        double yy = q.Y * y2, yz = q.Y * z2, zz = q.Z * z2;
        return new(
            (1 - yy - zz) * v.X + (xy - wz) * v.Y + (xz + wy) * v.Z,
            (xy + wz) * v.X + (1 - xx - zz) * v.Y + (yz - wx) * v.Z,
            (xz - wy) * v.X + (yz + wx) * v.Y + (1 - xx - yy) * v.Z);
    }

    public static double Dot(DoubleQ a, DoubleQ b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

    /// <summary>The angle between two rotations in degrees, whichever hemisphere each is written in.</summary>
    public static double AngleBetween(DoubleQ a, DoubleQ b) => 2 * Math.Acos(Math.Min(1, Math.Abs(Dot(a.Normalized(), b.Normalized())))) * 180 / Math.PI;

    public static DoubleQ AxisAngleRadians(Double3 axis, double radians)
    {
        Double3 scaled = axis.Normalized() * Math.Sin(radians * 0.5);
        return new(scaled.X, scaled.Y, scaled.Z, Math.Cos(radians * 0.5));
    }

    // floatQ.LookRotation, with its fallbacks for a forward parallel to up.
    public static DoubleQ LookRotation(Double3 forward, Double3 up)
    {
        if (forward == Double3.Zero)
            return Identity;
        forward = forward.InRange();
        up = up.InRange();
        Double3 look = forward.Normalized();
        Double3 side = Double3.Cross(up, look);
        if (IsApproximatelyZero(side.SqrMagnitude()))
        {
            side = Double3.Cross(AxisAngleRadians(Double3.Right, -Math.PI / 2) * forward, look);
            if (IsApproximatelyZero(side.SqrMagnitude()))
                side = Double3.Cross(AxisAngleRadians(Double3.Forward, Math.PI / 2) * forward, look);
        }
        side = side * (1 / side.Magnitude());
        Double3 upward = Double3.Cross(look, side);
        double trace = side.X + upward.Y + look.Z;
        if (trace > 0)
        {
            double root = Math.Sqrt(trace + 1);
            double factor = 0.5 / root;
            return new((upward.Z - look.Y) * factor, (look.X - side.Z) * factor, (side.Y - upward.X) * factor, root * 0.5);
        }
        if (side.X >= upward.Y && side.X >= look.Z)
        {
            double root = Math.Sqrt(1 + side.X - upward.Y - look.Z);
            double factor = 0.5 / root;
            return new(0.5 * root, (side.Y + upward.X) * factor, (side.Z + look.X) * factor, (upward.Z - look.Y) * factor);
        }
        if (upward.Y > look.Z)
        {
            double root = Math.Sqrt(1 + upward.Y - side.X - look.Z);
            double factor = 0.5 / root;
            return new((upward.X + side.Y) * factor, 0.5 * root, (look.Y + upward.Z) * factor, (look.X - side.Z) * factor);
        }
        {
            double root = Math.Sqrt(1 + look.Z - side.X - upward.Y);
            double factor = 0.5 / root;
            return new((look.X + side.Z) * factor, (look.Y + upward.Z) * factor, 0.5 * root, (side.Y - upward.X) * factor);
        }
    }

    // floatQ.FromToRotation for directions.
    public static DoubleQ FromToRotation(Double3 from, Double3 to)
    {
        if (from == to || from == Double3.Zero || to == Double3.Zero)
            return Identity;
        if (!double.IsNormal(from.SqrMagnitude() * to.SqrMagnitude()))
            (from, to) = (from.Normalized(), to.Normalized());
        double dot = Double3.Dot(from, to);
        Double3 cross = Double3.Cross(from, to);
        if (cross.SqrMagnitude() <= 1e-8 && dot < 0)
        {
            Double3 axis = Double3.Cross(Double3.Right, from);
            if (axis.SqrMagnitude() <= 1e-8)
                axis = Double3.Cross(Double3.Up, from);
            return AxisAngleRadians(axis.Normalized(), Math.PI);
        }
        return new DoubleQ(cross.X, cross.Y, cross.Z, Math.Sqrt(from.SqrMagnitude() * to.SqrMagnitude()) + dot).Normalized();
    }

    // MathX.Slerp: clamped, shortest arc, and b itself once the two are equal.
    public static DoubleQ Slerp(DoubleQ a, DoubleQ b, double lerp)
    {
        if (lerp <= 0)
            return a;
        if (lerp >= 1)
            return b;
        double cosine = Dot(a, b);
        if (cosine < 0)
        {
            b = b.Negated();
            cosine = -cosine;
        }
        if (cosine >= 1)
            return b;
        double angle = Math.Acos(cosine);
        double sine = Math.Sqrt(1 - cosine * cosine);
        double weightA = Math.Sin((1 - lerp) * angle) / sine;
        double weightB = Math.Sin(lerp * angle) / sine;
        return new(a.X * weightA + b.X * weightB, a.Y * weightA + b.Y * weightB, a.Z * weightA + b.Z * weightB, a.W * weightA + b.W * weightB);
    }

    // MathX.Approximately(value, 0f) with its default epsilon of 1e-6.
    private static bool IsApproximatelyZero(double value) => Math.Abs(value) < 1e-6;
}

// Column vectors, translation in the last column, as Elements.Core's double4x4.
public readonly partial record struct Double4x4
{
    public static readonly Double4x4 Identity = new(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);

    public static Double4x4 From(Float4x4 m) => new(
        m.M00, m.M01, m.M02, m.M03, m.M10, m.M11, m.M12, m.M13,
        m.M20, m.M21, m.M22, m.M23, m.M30, m.M31, m.M32, m.M33);

    public static Double4x4 Trs(Double3 position, DoubleQ rotation, Double3 scale)
    {
        Double3 axisX = rotation * Double3.Right * scale.X, axisY = rotation * Double3.Up * scale.Y, axisZ = rotation * Double3.Forward * scale.Z;
        return new(
            axisX.X, axisY.X, axisZ.X, position.X,
            axisX.Y, axisY.Y, axisZ.Y, position.Y,
            axisX.Z, axisY.Z, axisZ.Z, position.Z,
            0, 0, 0, 1);
    }

    public double this[int row, int column] => (row, column) switch
    {
        (0, 0) => M00, (0, 1) => M01, (0, 2) => M02, (0, 3) => M03,
        (1, 0) => M10, (1, 1) => M11, (1, 2) => M12, (1, 3) => M13,
        (2, 0) => M20, (2, 1) => M21, (2, 2) => M22, (2, 3) => M23,
        (3, 0) => M30, (3, 1) => M31, (3, 2) => M32, (3, 3) => M33,
        _ => throw new ArgumentOutOfRangeException(row is < 0 or > 3 ? nameof(row) : nameof(column)),
    };

    public static Double4x4 operator *(Double4x4 a, Double4x4 b)
    {
        Span<double> product = stackalloc double[16];
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
            {
                double sum = 0;
                for (int inner = 0; inner < 4; inner++)
                    sum += a[row, inner] * b[inner, column];
                product[row * 4 + column] = sum;
            }
        }
        return new(
            product[0], product[1], product[2], product[3], product[4], product[5], product[6], product[7],
            product[8], product[9], product[10], product[11], product[12], product[13], product[14], product[15]);
    }

    public Double3 TransformPoint(Double3 p) => new(
        M00 * p.X + M01 * p.Y + M02 * p.Z + M03,
        M10 * p.X + M11 * p.Y + M12 * p.Z + M13,
        M20 * p.X + M21 * p.Y + M22 * p.Z + M23);

    public Double3 TransformDirection(Double3 d) => new(
        M00 * d.X + M01 * d.Y + M02 * d.Z,
        M10 * d.X + M11 * d.Y + M12 * d.Z,
        M20 * d.X + M21 * d.Y + M22 * d.Z);

    public Double3 Translation() => new(M03, M13, M23);

    public double Determinant3x3() => M00 * (M11 * M22 - M12 * M21) - M01 * (M10 * M22 - M12 * M20) + M02 * (M10 * M21 - M11 * M20);

    // double4x4.Decompose, except a mirror stays as a negative X scale where the engine drops it.
    public void Decompose(out Double3 position, out DoubleQ rotation, out Double3 scale, out double shear)
    {
        position = Translation();
        Double3 columnX = new(M00, M10, M20), columnY = new(M01, M11, M21), columnZ = new(M02, M12, M22);
        var lengths = new Double3(columnX.Magnitude(), columnY.Magnitude(), columnZ.Magnitude());
        Double3 x = Axis(columnX, lengths.X);
        Double3 a = Axis(columnY, lengths.Y);
        Double3 b = Axis(columnZ, lengths.Z);
        rotation = FromAxes(a, b);
        // A flattened axis reads as infinite shear, so that no limit lets it through.
        shear = lengths.X == 0 || lengths.Y == 0 || lengths.Z == 0
            ? double.PositiveInfinity
            : Math.Max(Math.Abs(Double3.Dot(x, a)), Math.Max(Math.Abs(Double3.Dot(x, b)), Math.Abs(Double3.Dot(a, b))));
        double determinant = Determinant3x3();
        if (!double.IsNormal(determinant))
            determinant = Double3.Dot(x, Double3.Cross(a, b));
        scale = determinant < 0 ? lengths with { X = -lengths.X } : lengths;
    }

    // A flattened axis keeps the engine's NaN.
    private static Double3 Axis(Double3 column, double length)
        => double.IsNormal(column.SqrMagnitude()) || length == 0 ? column * (1 / length) : column.Normalized();

    // The engine takes X from Y cross Z, so the X column never turns the rotation.
    private static DoubleQ FromAxes(Double3 a, Double3 b)
    {
        Double3 side = Double3.Cross(a, b);
        double trace = side.X + a.Y + b.Z;
        if (trace > 0.0)
        {
            double root = Math.Sqrt(trace + 1.0);
            double factor = 0.5 / root;
            return new((a.Z - b.Y) * factor, (b.X - side.Z) * factor, (side.Y - a.X) * factor, root * 0.5);
        }
        if (side.X >= a.Y && side.X >= b.Z)
        {
            double root = Math.Sqrt(1.0 + side.X - a.Y - b.Z);
            double factor = 0.5 / root;
            return new(0.5 * root, (side.Y + a.X) * factor, (side.Z + b.X) * factor, (a.Z - b.Y) * factor);
        }
        if (a.Y > b.Z)
        {
            double root = Math.Sqrt(1.0 + a.Y - side.X - b.Z);
            double factor = 0.5 / root;
            return new((a.X + side.Y) * factor, 0.5 * root, (b.Y + a.Z) * factor, (b.X - side.Z) * factor);
        }
        {
            double root = Math.Sqrt(1.0 + b.Z - side.X - a.Y);
            double factor = 0.5 / root;
            return new((b.X + side.Z) * factor, (b.Y + a.Z) * factor, 0.5 * root, (side.Y - a.X) * factor);
        }
    }

    // False where double4x4.AffineInverseFast returns a zero matrix.
    public bool TryAffineInverseFast(out Double4x4 inverse)
    {
        double determinant = Determinant3x3();
        if (!double.IsNormal(determinant))
            return TryBalancedAffineInverse(out inverse);
        determinant = 1.0 / determinant;
        double r00 = (M11 * M22 - M12 * M21) * determinant;
        double r01 = (M02 * M21 - M22 * M01) * determinant;
        double r02 = (M01 * M12 - M11 * M02) * determinant;
        double r10 = (M12 * M20 - M10 * M22) * determinant;
        double r11 = (M00 * M22 - M02 * M20) * determinant;
        double r12 = (M02 * M10 - M00 * M12) * determinant;
        double r20 = (M10 * M21 - M11 * M20) * determinant;
        double r21 = (M01 * M20 - M00 * M21) * determinant;
        double r22 = (M00 * M11 - M01 * M10) * determinant;
        inverse = new(
            r00, r01, r02, 0.0 - (r00 * M03 + r01 * M13 + r02 * M23),
            r10, r11, r12, 0.0 - (r10 * M03 + r11 * M13 + r12 * M23),
            r20, r21, r22, 0.0 - (r20 * M03 + r21 * M13 + r22 * M23),
            0.0, 0.0, 0.0, 1.0);
        return IsFinite(ref inverse);
    }

    // False where double4x4.Inverse returns a zero matrix.
    public bool TryInvert(out Double4x4 inverse)
    {
        double s0 = M20 * M31 - M21 * M30, s1 = M20 * M32 - M22 * M30, s2 = M23 * M30 - M20 * M33;
        double s3 = M21 * M32 - M22 * M31, s4 = M23 * M31 - M21 * M33, s5 = M22 * M33 - M23 * M32;
        double c00 = M11 * s5 + M12 * s4 + M13 * s3;
        double c01 = M10 * s5 + M12 * s2 + M13 * s1;
        double c02 = M10 * (0.0 - s4) + M11 * s2 + M13 * s0;
        double c03 = M10 * s3 + M11 * (0.0 - s1) + M12 * s0;
        double determinant = M00 * c00 - M01 * c01 + M02 * c02 - M03 * c03;
        if (!double.IsNormal(determinant))
            return TryBalancedInverse(out inverse);
        double d = 1.0 / determinant;
        double t0 = M00 * M11 - M01 * M10, t1 = M00 * M12 - M02 * M10, t2 = M03 * M10 - M00 * M13;
        double t3 = M01 * M12 - M02 * M11, t4 = M03 * M11 - M01 * M13, t5 = M02 * M13 - M03 * M12;
        double c10 = M01 * s5 + M02 * s4 + M03 * s3;
        double c11 = M00 * s5 + M02 * s2 + M03 * s1;
        double c12 = M00 * (0.0 - s4) + M01 * s2 + M03 * s0;
        double c13 = M00 * s3 + M01 * (0.0 - s1) + M02 * s0;
        double c20 = M31 * t5 + M32 * t4 + M33 * t3;
        double c21 = M30 * t5 + M32 * t2 + M33 * t1;
        double c22 = M30 * (0.0 - t4) + M31 * t2 + M33 * t0;
        double c23 = M30 * t3 + M31 * (0.0 - t1) + M32 * t0;
        double c30 = M21 * t5 + M22 * t4 + M23 * t3;
        double c31 = M20 * t5 + M22 * t2 + M23 * t1;
        double c32 = M20 * (0.0 - t4) + M21 * t2 + M23 * t0;
        double c33 = M20 * t3 + M21 * (0.0 - t1) + M22 * t0;
        inverse = new(
            c00 * d, (0.0 - c10) * d, c20 * d, (0.0 - c30) * d,
            (0.0 - c01) * d, c11 * d, (0.0 - c21) * d, c31 * d,
            c02 * d, (0.0 - c12) * d, c22 * d, (0.0 - c32) * d,
            (0.0 - c03) * d, c13 * d, (0.0 - c23) * d, c33 * d);
        return IsFinite(ref inverse);
    }

    private static bool IsFinite(ref Double4x4 matrix)
    {
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
            {
                if (!double.IsFinite(matrix[row, column]))
                {
                    matrix = default;
                    return false;
                }
            }
        }
        return true;
    }

    // inverse(R M C) is inverse(C) inverse(M) inverse(R), and powers of two scale without rounding.
    private bool TryBalancedInverse(out Double4x4 inverse)
    {
        inverse = default;
        Span<int> rows = stackalloc int[4], columns = stackalloc int[4];
        Span<double> balanced = stackalloc double[16];
        if (!TryBalance(4, balanced, rows, columns))
            return false;
        var scaled = new Double4x4(
            balanced[0], balanced[1], balanced[2], balanced[3], balanced[4], balanced[5], balanced[6], balanced[7],
            balanced[8], balanced[9], balanced[10], balanced[11], balanced[12], balanced[13], balanced[14], balanced[15]);
        if (!double.IsNormal(scaled.Determinant()) || !scaled.TryInvert(out Double4x4 found))
            return false;
        Span<double> values = stackalloc double[16];
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
                values[row * 4 + column] = Math.ScaleB(found[row, column], columns[row] + rows[column]);
        }
        inverse = new(
            values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7],
            values[8], values[9], values[10], values[11], values[12], values[13], values[14], values[15]);
        return IsFinite(ref inverse);
    }

    private bool TryBalancedAffineInverse(out Double4x4 inverse)
    {
        inverse = default;
        Span<int> rows = stackalloc int[3], columns = stackalloc int[3];
        Span<double> balanced = stackalloc double[9];
        if (!TryBalance(3, balanced, rows, columns))
            return false;
        var scaled = new Double4x4(
            balanced[0], balanced[1], balanced[2], 0, balanced[3], balanced[4], balanced[5], 0,
            balanced[6], balanced[7], balanced[8], 0, 0, 0, 0, 1);
        if (!double.IsNormal(scaled.Determinant3x3()) || !scaled.TryAffineInverseFast(out Double4x4 found))
            return false;
        Span<double> r = stackalloc double[9];
        for (int row = 0; row < 3; row++)
        {
            for (int column = 0; column < 3; column++)
                r[row * 3 + column] = Math.ScaleB(found[row, column], columns[row] + rows[column]);
        }
        inverse = new(
            r[0], r[1], r[2], 0.0 - (r[0] * M03 + r[1] * M13 + r[2] * M23),
            r[3], r[4], r[5], 0.0 - (r[3] * M03 + r[4] * M13 + r[5] * M23),
            r[6], r[7], r[8], 0.0 - (r[6] * M03 + r[7] * M13 + r[8] * M23),
            0.0, 0.0, 0.0, 1.0);
        return IsFinite(ref inverse);
    }

    // False for a matrix holding a zero row or column, a NaN or an infinity.
    private bool TryBalance(int size, Span<double> balanced, Span<int> rows, Span<int> columns)
    {
        for (int row = 0; row < size; row++)
        {
            double largest = 0;
            for (int column = 0; column < size; column++)
                largest = Math.Max(largest, Math.Abs(balanced[row * size + column] = this[row, column]));
            if (!(largest > 0 && double.IsFinite(largest)))
                return false;
            rows[row] = -Math.ILogB(largest);
            for (int column = 0; column < size; column++)
                balanced[row * size + column] = Math.ScaleB(balanced[row * size + column], rows[row]);
        }
        for (int column = 0; column < size; column++)
        {
            double largest = 0;
            for (int row = 0; row < size; row++)
                largest = Math.Max(largest, Math.Abs(balanced[row * size + column]));
            if (largest == 0)
                return false;
            columns[column] = -Math.ILogB(largest);
            for (int row = 0; row < size; row++)
                balanced[row * size + column] = Math.ScaleB(balanced[row * size + column], columns[column]);
        }
        return true;
    }

    private double Determinant()
    {
        double s0 = M20 * M31 - M21 * M30, s1 = M20 * M32 - M22 * M30, s2 = M23 * M30 - M20 * M33;
        double s3 = M21 * M32 - M22 * M31, s4 = M23 * M31 - M21 * M33, s5 = M22 * M33 - M23 * M32;
        return M00 * (M11 * s5 + M12 * s4 + M13 * s3) - M01 * (M10 * s5 + M12 * s2 + M13 * s1)
            + M02 * (M10 * (0.0 - s4) + M11 * s2 + M13 * s0) - M03 * (M10 * s3 + M11 * (0.0 - s1) + M12 * s0);
    }
}
