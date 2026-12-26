using Resonite.Assets.Values;

namespace Resonite.Assets.Fbx;

/// <summary>The FBX SDK's transform composition in double precision, column vectors, row-major.</summary>
public static class FbxTransforms
{
    private const double OrthogonalityTolerance = 1e-6;

    public static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    /// <summary>The file lists a matrix column after column, so entry i of the list is row i mod 4, column i div 4.</summary>
    public static double[] FromFileOrder(double[] listed)
    {
        double[] matrix = new double[16];
        for (int index = 0; index < 16; index++)
            matrix[index % 4 * 4 + index / 4] = listed[index];
        return matrix;
    }

    public static double[] Multiply(double[] left, double[] right)
    {
        double[] product = new double[16];
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
            {
                double sum = 0;
                for (int inner = 0; inner < 4; inner++)
                    sum += left[row * 4 + inner] * right[inner * 4 + column];
                product[row * 4 + column] = sum;
            }
        }
        return product;
    }

    public static double[] Translation(double[] offset) => [1, 0, 0, offset[0], 0, 1, 0, offset[1], 0, 0, 1, offset[2], 0, 0, 0, 1];

    public static double[] Scaling(double[] factor) => [factor[0], 0, 0, 0, 0, factor[1], 0, 0, 0, 0, factor[2], 0, 0, 0, 0, 1];

    public static double[] AxisRotation(int axis, double degrees)
    {
        double radians = degrees * Math.PI / 180, cosine = Math.Cos(radians), sine = Math.Sin(radians);
        return axis switch
        {
            0 => [1, 0, 0, 0, 0, cosine, -sine, 0, 0, sine, cosine, 0, 0, 0, 0, 1],
            1 => [cosine, 0, sine, 0, 0, 1, 0, 0, -sine, 0, cosine, 0, 0, 0, 0, 1],
            _ => [cosine, -sine, 0, 0, sine, cosine, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
        };
    }

    /// <summary>The first axis the order names turns first, so XYZ is Rz * Ry * Rx.</summary>
    public static double[] Euler(double[] degrees, FbxRotationOrder order)
    {
        int[] axes = order switch
        {
            FbxRotationOrder.XYZ => [0, 1, 2],
            FbxRotationOrder.XZY => [0, 2, 1],
            FbxRotationOrder.YZX => [1, 2, 0],
            FbxRotationOrder.YXZ => [1, 0, 2],
            FbxRotationOrder.ZXY => [2, 0, 1],
            FbxRotationOrder.ZYX => [2, 1, 0],
            _ => throw new NotSupportedException("Spheric XYZ rotation order is not an Euler order, and the import refuses it."),
        };
        double[] matrix = Identity();
        foreach (int axis in axes)
            matrix = Multiply(AxisRotation(axis, degrees[axis]), matrix);
        return matrix;
    }

    public static double[] Inverse(double[] matrix)
    {
        double[] augmented = new double[32];
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
                augmented[row * 8 + column] = matrix[row * 4 + column];
            augmented[row * 8 + 4 + row] = 1;
        }
        for (int pivot = 0; pivot < 4; pivot++)
        {
            int best = pivot;
            for (int row = pivot + 1; row < 4; row++)
                if (Math.Abs(augmented[row * 8 + pivot]) > Math.Abs(augmented[best * 8 + pivot]))
                    best = row;
            if (Math.Abs(augmented[best * 8 + pivot]) < 1e-300)
                throw new InvalidDataException("A matrix with no inverse.");
            for (int column = 0; column < 8; column++)
                (augmented[pivot * 8 + column], augmented[best * 8 + column]) = (augmented[best * 8 + column], augmented[pivot * 8 + column]);
            double divisor = augmented[pivot * 8 + pivot];
            for (int column = 0; column < 8; column++)
                augmented[pivot * 8 + column] /= divisor;
            for (int row = 0; row < 4; row++)
            {
                if (row == pivot)
                    continue;
                double factor = augmented[row * 8 + pivot];
                for (int column = 0; column < 8; column++)
                    augmented[row * 8 + column] -= factor * augmented[pivot * 8 + column];
            }
        }
        double[] inverse = new double[16];
        for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
                inverse[row * 4 + column] = augmented[row * 8 + 4 + column];
        return inverse;
    }

    /// <summary>T * Roff * Rp * Rpre * R * Rpost^-1 * Rp^-1 * Soff * Sp * S * Sp^-1, the order FbxNode documents.</summary>
    public static double[] Local(FbxTransformProperties transform)
    {
        double[] rotationPivot = Translation(transform.RotationPivot);
        double[] scalingPivot = Translation(transform.ScalingPivot);
        double[][] chain =
        [
            Translation(transform.Translation),
            Translation(transform.RotationOffset),
            rotationPivot,
            Euler(transform.PreRotation, FbxRotationOrder.XYZ),
            Euler(transform.Rotation, transform.RotationOrder),
            Inverse(Euler(transform.PostRotation, FbxRotationOrder.XYZ)),
            Inverse(rotationPivot),
            Translation(transform.ScalingOffset),
            scalingPivot,
            Scaling(transform.Scaling),
            Inverse(scalingPivot),
        ];
        return chain.Aggregate(Identity(), Multiply);
    }

    // Assimp turns the geometric rotation by the node's rotation order, and the engine imports through it.
    public static double[] Geometric(FbxTransformProperties transform) =>
        Multiply(Multiply(Translation(transform.GeometricTranslation), Euler(transform.GeometricRotation, transform.RotationOrder)), Scaling(transform.GeometricScaling));

    /// <summary>The matrix seen across the X mirror, with 0.0 minus a value so a zero stays positive.</summary>
    public static double[] Mirror(double[] matrix)
    {
        double[] mirrored = (double[])matrix.Clone();
        for (int row = 0; row < 4; row++)
        {
            for (int column = 0; column < 4; column++)
            {
                if ((row == 0) != (column == 0))
                    mirrored[row * 4 + column] = 0.0 - mirrored[row * 4 + column];
            }
        }
        return mirrored;
    }

    public static FbxEngineTransform ToEngine(double[] fileMatrix, out bool sheared) => Decompose(Mirror(fileMatrix), out sheared);

    public static FbxEngineTransform ToEngine(double[] fileMatrix) => ToEngine(fileMatrix, out _);

    /// <summary>Splits a matrix into position, rotation and scale and flags columns that are not orthogonal.</summary>
    public static FbxEngineTransform Decompose(double[] matrix, out bool sheared)
    {
        double[][] columns = [[matrix[0], matrix[4], matrix[8]], [matrix[1], matrix[5], matrix[9]], [matrix[2], matrix[6], matrix[10]]];
        double[] lengths = [.. columns.Select(Length)];
        double determinant = Determinant3(columns);
        if (determinant < 0)
            lengths[0] = -lengths[0];
        double[][] axes = [.. columns.Select((column, index) => lengths[index] == 0 ? column : [column[0] / lengths[index], column[1] / lengths[index], column[2] / lengths[index]])];
        sheared = Math.Abs(Dot(axes[0], axes[1])) > OrthogonalityTolerance || Math.Abs(Dot(axes[0], axes[2])) > OrthogonalityTolerance || Math.Abs(Dot(axes[1], axes[2])) > OrthogonalityTolerance;
        FloatQ rotation = Quaternion(axes);
        float Narrowed(double value, string part) =>
            float.IsFinite((float)value) || !Array.TrueForAll(matrix, double.IsFinite) ? (float)value
                : throw new InvalidDataException($"A transform's {part} is {NumberWords.Of(value)}, which does not fit a 32-bit float.");
        var position = new Float3(Narrowed(matrix[3], "position"), Narrowed(matrix[7], "position"), Narrowed(matrix[11], "position"));
        var scale = new Float3(Narrowed(lengths[0], "scale"), Narrowed(lengths[1], "scale"), Narrowed(lengths[2], "scale"));
        return new FbxEngineTransform(position, rotation, scale);
    }

    private static double Length(double[] vector) => Math.Sqrt(Dot(vector, vector));

    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

    private static double Determinant3(double[][] c) =>
        c[0][0] * (c[1][1] * c[2][2] - c[2][1] * c[1][2]) - c[1][0] * (c[0][1] * c[2][2] - c[2][1] * c[0][2]) + c[2][0] * (c[0][1] * c[1][2] - c[1][1] * c[0][2]);

    /// <summary>The quaternion of a rotation whose columns are the given unit axes.</summary>
    public static FloatQ Quaternion(double[][] axes)
    {
        double m00 = axes[0][0], m10 = axes[0][1], m20 = axes[0][2];
        double m01 = axes[1][0], m11 = axes[1][1], m21 = axes[1][2];
        double m02 = axes[2][0], m12 = axes[2][1], m22 = axes[2][2];
        double trace = m00 + m11 + m22, x, y, z, w;
        if (trace > 0)
        {
            double s = Math.Sqrt(trace + 1) * 2;
            w = s / 4; x = (m21 - m12) / s; y = (m02 - m20) / s; z = (m10 - m01) / s;
        }
        else if (m00 > m11 && m00 > m22)
        {
            double s = Math.Sqrt(1 + m00 - m11 - m22) * 2;
            w = (m21 - m12) / s; x = s / 4; y = (m01 + m10) / s; z = (m02 + m20) / s;
        }
        else if (m11 > m22)
        {
            double s = Math.Sqrt(1 + m11 - m00 - m22) * 2;
            w = (m02 - m20) / s; x = (m01 + m10) / s; y = s / 4; z = (m12 + m21) / s;
        }
        else
        {
            double s = Math.Sqrt(1 + m22 - m00 - m11) * 2;
            w = (m10 - m01) / s; x = (m02 + m20) / s; y = (m12 + m21) / s; z = s / 4;
        }
        double norm = Math.Sqrt(x * x + y * y + z * z + w * w);
        return new FloatQ((float)(x / norm), (float)(y / norm), (float)(z / norm), (float)(w / norm));
    }
}
