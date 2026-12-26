use crate::error::{invalid_data, not_supported, number_words, Result};
use crate::fbx::scene_file::{FbxEngineTransform, FbxRotationOrder, FbxTransformProperties};
use crate::values::{Float3, FloatQ};

pub type Matrix = [f64; 16];

const ORTHOGONALITY_TOLERANCE: f64 = 1e-6;
const SINGULAR_PIVOT: f64 = 1e-300;

pub const IDENTITY: Matrix = [
    1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
];

/// The file lists a matrix column after column, so entry i of the list is row i mod 4, column i div 4.
pub fn from_file_order(listed: &[f64]) -> Matrix {
    let mut matrix = [0.0; 16];
    for (index, value) in listed.iter().take(16).enumerate() {
        matrix[index % 4 * 4 + index / 4] = *value;
    }
    matrix
}

pub fn multiply(left: &Matrix, right: &Matrix) -> Matrix {
    let mut product = [0.0; 16];
    for row in 0..4 {
        for column in 0..4 {
            let mut sum = 0.0;
            for inner in 0..4 {
                sum += left[row * 4 + inner] * right[inner * 4 + column];
            }
            product[row * 4 + column] = sum;
        }
    }
    product
}

pub fn translation(offset: [f64; 3]) -> Matrix {
    [
        1.0, 0.0, 0.0, offset[0], 0.0, 1.0, 0.0, offset[1], 0.0, 0.0, 1.0, offset[2], 0.0, 0.0,
        0.0, 1.0,
    ]
}

pub fn scaling(factor: [f64; 3]) -> Matrix {
    [
        factor[0], 0.0, 0.0, 0.0, 0.0, factor[1], 0.0, 0.0, 0.0, 0.0, factor[2], 0.0, 0.0, 0.0,
        0.0, 1.0,
    ]
}

pub fn axis_rotation(axis: usize, degrees: f64) -> Matrix {
    let radians = degrees * std::f64::consts::PI / 180.0;
    let (sine, cosine) = (radians.sin(), radians.cos());
    match axis {
        0 => [
            1.0, 0.0, 0.0, 0.0, 0.0, cosine, -sine, 0.0, 0.0, sine, cosine, 0.0, 0.0, 0.0, 0.0, 1.0,
        ],
        1 => [
            cosine, 0.0, sine, 0.0, 0.0, 1.0, 0.0, 0.0, -sine, 0.0, cosine, 0.0, 0.0, 0.0, 0.0, 1.0,
        ],
        _ => [
            cosine, -sine, 0.0, 0.0, sine, cosine, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ],
    }
}

/// The first axis the order names turns first, so XYZ is Rz * Ry * Rx.
pub fn euler(degrees: [f64; 3], order: FbxRotationOrder) -> Result<Matrix> {
    let axes = match order {
        FbxRotationOrder::Xyz => [0, 1, 2],
        FbxRotationOrder::Xzy => [0, 2, 1],
        FbxRotationOrder::Yzx => [1, 2, 0],
        FbxRotationOrder::Yxz => [1, 0, 2],
        FbxRotationOrder::Zxy => [2, 0, 1],
        FbxRotationOrder::Zyx => [2, 1, 0],
        FbxRotationOrder::SphericXyz => {
            return Err(not_supported(
                "Spheric XYZ rotation order is not an Euler order, and the import refuses it.",
            ))
        }
    };
    let mut matrix = IDENTITY;
    for axis in axes {
        matrix = multiply(&axis_rotation(axis, degrees[axis]), &matrix);
    }
    Ok(matrix)
}

pub fn inverse(matrix: &Matrix) -> Result<Matrix> {
    let mut augmented = [0.0; 32];
    for row in 0..4 {
        for column in 0..4 {
            augmented[row * 8 + column] = matrix[row * 4 + column];
        }
        augmented[row * 8 + 4 + row] = 1.0;
    }
    for pivot in 0..4 {
        let mut best = pivot;
        for row in pivot + 1..4 {
            if augmented[row * 8 + pivot].abs() > augmented[best * 8 + pivot].abs() {
                best = row;
            }
        }
        if augmented[best * 8 + pivot].abs() < SINGULAR_PIVOT {
            return Err(invalid_data("A matrix with no inverse."));
        }
        for column in 0..8 {
            augmented.swap(pivot * 8 + column, best * 8 + column);
        }
        let divisor = augmented[pivot * 8 + pivot];
        for column in 0..8 {
            augmented[pivot * 8 + column] /= divisor;
        }
        for row in 0..4 {
            if row == pivot {
                continue;
            }
            let factor = augmented[row * 8 + pivot];
            for column in 0..8 {
                augmented[row * 8 + column] -= factor * augmented[pivot * 8 + column];
            }
        }
    }
    let mut result = [0.0; 16];
    for row in 0..4 {
        for column in 0..4 {
            result[row * 4 + column] = augmented[row * 8 + 4 + column];
        }
    }
    Ok(result)
}

/// T * Roff * Rp * Rpre * R * Rpost^-1 * Rp^-1 * Soff * Sp * S * Sp^-1, the order FbxNode documents.
pub fn local(transform: &FbxTransformProperties) -> Result<Matrix> {
    let rotation_pivot = translation(transform.rotation_pivot);
    let scaling_pivot = translation(transform.scaling_pivot);
    let chain = [
        translation(transform.translation),
        translation(transform.rotation_offset),
        rotation_pivot,
        euler(transform.pre_rotation, FbxRotationOrder::Xyz)?,
        euler(transform.rotation, transform.rotation_order)?,
        inverse(&euler(transform.post_rotation, FbxRotationOrder::Xyz)?)?,
        inverse(&rotation_pivot)?,
        translation(transform.scaling_offset),
        scaling_pivot,
        scaling(transform.scaling),
        inverse(&scaling_pivot)?,
    ];
    Ok(chain
        .iter()
        .fold(IDENTITY, |product, item| multiply(&product, item)))
}

// Assimp turns the geometric rotation by the node's rotation order, and the engine imports through it.
pub fn geometric(transform: &FbxTransformProperties) -> Result<Matrix> {
    let rotation = euler(transform.geometric_rotation, transform.rotation_order)?;
    Ok(multiply(
        &multiply(&translation(transform.geometric_translation), &rotation),
        &scaling(transform.geometric_scaling),
    ))
}

/// The matrix seen across the X mirror, with 0.0 minus a value so a zero stays positive.
pub fn mirror(matrix: &Matrix) -> Matrix {
    let mut mirrored = *matrix;
    for row in 0..4 {
        for column in 0..4 {
            if (row == 0) != (column == 0) {
                mirrored[row * 4 + column] = 0.0 - mirrored[row * 4 + column];
            }
        }
    }
    mirrored
}

/// The engine transform of a file matrix and whether the matrix is sheared.
pub fn to_engine(file_matrix: &Matrix) -> (FbxEngineTransform, bool) {
    decompose(&mirror(file_matrix))
}

fn dot(first: [f64; 3], second: [f64; 3]) -> f64 {
    first[0] * second[0] + first[1] * second[1] + first[2] * second[2]
}

fn determinant(columns: &[[f64; 3]; 3]) -> f64 {
    columns[0][0] * (columns[1][1] * columns[2][2] - columns[2][1] * columns[1][2])
        - columns[1][0] * (columns[0][1] * columns[2][2] - columns[2][1] * columns[0][2])
        + columns[2][0] * (columns[0][1] * columns[1][2] - columns[1][1] * columns[0][2])
}

/// Splits a matrix into position, rotation and scale and flags columns that are not orthogonal.
pub fn decompose(matrix: &Matrix) -> (FbxEngineTransform, bool) {
    let columns = [
        [matrix[0], matrix[4], matrix[8]],
        [matrix[1], matrix[5], matrix[9]],
        [matrix[2], matrix[6], matrix[10]],
    ];
    let mut lengths = columns.map(|column| dot(column, column).sqrt());
    if determinant(&columns) < 0.0 {
        lengths[0] = -lengths[0];
    }
    let mut axes = columns;
    for (axis, length) in axes.iter_mut().zip(lengths) {
        if length != 0.0 {
            *axis = [axis[0] / length, axis[1] / length, axis[2] / length];
        }
    }
    let sheared = dot(axes[0], axes[1]).abs() > ORTHOGONALITY_TOLERANCE
        || dot(axes[0], axes[2]).abs() > ORTHOGONALITY_TOLERANCE
        || dot(axes[1], axes[2]).abs() > ORTHOGONALITY_TOLERANCE;
    let transform = FbxEngineTransform {
        position: Float3::new(matrix[3] as f32, matrix[7] as f32, matrix[11] as f32),
        rotation: quaternion(&axes),
        scale: Float3::new(lengths[0] as f32, lengths[1] as f32, lengths[2] as f32),
    };
    (transform, sheared)
}

// to_engine, refusing a finite transform whose position or scale no float32 holds.
pub(crate) fn narrowed_to_engine(file_matrix: &Matrix) -> Result<(FbxEngineTransform, bool)> {
    let (engine, sheared) = to_engine(file_matrix);
    if file_matrix.iter().all(|value| value.is_finite()) {
        let scale = [engine.scale.x, engine.scale.y, engine.scale.z];
        let length = |axis: usize| {
            (0..3)
                .map(|row| file_matrix[row * 4 + axis] * file_matrix[row * 4 + axis])
                .sum::<f64>()
                .sqrt()
        };
        let position = [-file_matrix[3], file_matrix[7], file_matrix[11]];
        let refused = |part: &str, value: f64| {
            Err(invalid_data(format!(
                "A transform's {part} is {}, which does not fit a 32-bit float.",
                number_words(value)
            )))
        };
        if let Some(&value) = position.iter().find(|value| (**value as f32).is_infinite()) {
            return refused("position", value);
        }
        if let Some(axis) = scale.iter().position(|value| !value.is_finite()) {
            return refused("scale", length(axis));
        }
    }
    Ok((engine, sheared))
}

/// The quaternion of a rotation whose columns are the given unit axes.
pub fn quaternion(axes: &[[f64; 3]; 3]) -> FloatQ {
    let (m00, m10, m20) = (axes[0][0], axes[0][1], axes[0][2]);
    let (m01, m11, m21) = (axes[1][0], axes[1][1], axes[1][2]);
    let (m02, m12, m22) = (axes[2][0], axes[2][1], axes[2][2]);
    let trace = m00 + m11 + m22;
    let (quat_x, quat_y, quat_z, quat_w);
    if trace > 0.0 {
        let divisor = (trace + 1.0).sqrt() * 2.0;
        quat_w = divisor / 4.0;
        quat_x = (m21 - m12) / divisor;
        quat_y = (m02 - m20) / divisor;
        quat_z = (m10 - m01) / divisor;
    } else if m00 > m11 && m00 > m22 {
        let divisor = (1.0 + m00 - m11 - m22).sqrt() * 2.0;
        quat_w = (m21 - m12) / divisor;
        quat_x = divisor / 4.0;
        quat_y = (m01 + m10) / divisor;
        quat_z = (m02 + m20) / divisor;
    } else if m11 > m22 {
        let divisor = (1.0 + m11 - m00 - m22).sqrt() * 2.0;
        quat_w = (m02 - m20) / divisor;
        quat_x = (m01 + m10) / divisor;
        quat_y = divisor / 4.0;
        quat_z = (m12 + m21) / divisor;
    } else {
        let divisor = (1.0 + m22 - m00 - m11).sqrt() * 2.0;
        quat_w = (m10 - m01) / divisor;
        quat_x = (m02 + m20) / divisor;
        quat_y = (m12 + m21) / divisor;
        quat_z = divisor / 4.0;
    }
    let norm = (quat_x * quat_x + quat_y * quat_y + quat_z * quat_z + quat_w * quat_w).sqrt();
    FloatQ::new(
        (quat_x / norm) as f32,
        (quat_y / norm) as f32,
        (quat_z / norm) as f32,
        (quat_w / norm) as f32,
    )
}
