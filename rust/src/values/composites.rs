use crate::binary::ByteReader;
use crate::error::Result;
use crate::json::Json;
use crate::values::element::{
    composite_from_json, composite_to_json, read_composite, write_composite, Composite, Element,
    Layout,
};
use crate::values::ElementType;

// Fixed-size engine value types, each a run of identical components. Matrices are row-major: m01 is row 0, column 1, the order Elements.Core writes them in.
macro_rules! composites {
    ($($name:ident($part:ty, $layout:ident) { $($field:ident),+ })+) => {$(
        #[derive(Clone, Copy, Debug, Default, PartialEq)]
        pub struct $name {
            $(pub $field: $part),+
        }

        impl $name {
            #[allow(clippy::too_many_arguments)]
            pub const fn new($($field: $part),+) -> Self {
                Self { $($field),+ }
            }
        }

        impl Composite for $name {
            type Part = $part;
            const LAYOUT: Layout = Layout::$layout;

            fn part(&self, index: usize) -> $part {
                [$(self.$field),+][index]
            }

            #[allow(unused_assignments)]
            fn try_from_parts(mut next: impl FnMut(usize) -> Result<$part>) -> Result<Self> {
                let mut index = 0;
                Ok(Self {
                    $($field: {
                        let part = next(index)?;
                        index += 1;
                        part
                    }),+
                })
            }
        }

        impl Element for $name {
            const ELEMENT_TYPE: ElementType = ElementType::$name;
            const HAS_JSON_FORM: bool = Layout::$layout.has_json_form;

            fn read(reader: &mut ByteReader) -> Result<Self> {
                read_composite(reader)
            }

            fn write(&self, output: &mut Vec<u8>) -> Result<()> {
                write_composite(self, output)
            }

            fn from_json(json: &Json) -> Result<Self> {
                composite_from_json(json)
            }

            fn to_json(&self) -> Result<Json> {
                composite_to_json(self)
            }
        }
    )+};
}

composites! {
    Bool2(bool, XY) { x, y }
    Bool3(bool, XYZ) { x, y, z }
    Bool4(bool, XYZW) { x, y, z, w }
    Int2(i32, XY) { x, y }
    Int3(i32, XYZ) { x, y, z }
    Int4(i32, XYZW) { x, y, z, w }
    UInt2(u32, XY) { x, y }
    UInt3(u32, XYZ) { x, y, z }
    UInt4(u32, XYZW) { x, y, z, w }
    Long2(i64, XY) { x, y }
    Long3(i64, XYZ) { x, y, z }
    Long4(i64, XYZW) { x, y, z, w }
    Float2(f32, XY) { x, y }
    Float3(f32, XYZ) { x, y, z }
    Float4(f32, XYZW) { x, y, z, w }
    FloatQ(f32, XYZW) { x, y, z, w }
    Float2x2(f32, MATRIX2) { m00, m01, m10, m11 }
    Float3x3(f32, MATRIX3) { m00, m01, m02, m10, m11, m12, m20, m21, m22 }
    Float4x4(f32, MATRIX4) { m00, m01, m02, m03, m10, m11, m12, m13, m20, m21, m22, m23, m30, m31, m32, m33 }
    Double2(f64, XY) { x, y }
    Double3(f64, XYZ) { x, y, z }
    Double4(f64, XYZW) { x, y, z, w }
    DoubleQ(f64, XYZW) { x, y, z, w }
    Double2x2(f64, MATRIX2) { m00, m01, m10, m11 }
    Double3x3(f64, MATRIX3) { m00, m01, m02, m10, m11, m12, m20, m21, m22 }
    Double4x4(f64, MATRIX4) { m00, m01, m02, m03, m10, m11, m12, m13, m20, m21, m22, m23, m30, m31, m32, m33 }
    Color(f32, RGBA) { r, g, b, a }
    Color32(u8, RGBA) { r, g, b, a }
}

impl FloatQ {
    pub const IDENTITY: FloatQ = FloatQ::new(0.0, 0.0, 0.0, 1.0);
}

impl DoubleQ {
    pub const IDENTITY: DoubleQ = DoubleQ::new(0.0, 0.0, 0.0, 1.0);
}

impl Float4x4 {
    pub const IDENTITY: Float4x4 = Float4x4::new(
        1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    );
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bool_vectors_pack_into_one_byte() {
        let mut written = Vec::new();
        Bool3::new(true, false, true).write(&mut written).unwrap();
        assert_eq!(vec![0b101], written);
        assert_eq!(
            Bool3::new(true, false, true),
            Bool3::read(&mut ByteReader::new(&written)).unwrap()
        );
    }

    #[test]
    fn missing_alpha_is_opaque_and_other_parts_zero() {
        let json = Json::parse(br#"{"r": 1, "g": 0}"#).unwrap();
        assert_eq!(
            Color::new(1.0, 0.0, 0.0, 1.0),
            Color::from_json(&json).unwrap()
        );
        assert_eq!(
            Color32::new(1, 0, 0, 255),
            Color32::from_json(&json).unwrap()
        );
        assert_eq!(
            Float4::default(),
            Float4::from_json(&Json::parse(b"{}").unwrap()).unwrap()
        );
    }

    #[test]
    fn matrices_have_no_json_form() {
        assert!(Float4x4::IDENTITY.to_json().is_err());
        const { assert!(!Double2x2::HAS_JSON_FORM) };
    }
}
