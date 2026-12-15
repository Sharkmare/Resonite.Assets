mod composites;
mod element;

pub use composites::*;
pub use element::{Component, Composite, Element, Layout};

use crate::error::{invalid_data, not_supported, Result};

// The element type table of Elements.Assets.AnimX, in its index order: the index is what a file stores.
#[rustfmt::skip]
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
#[repr(u8)]
pub enum ElementType {
    Bool, Bool2, Bool3, Bool4,
    Byte, UShort, UInt, ULong, SByte, Short, Int, Long,
    Int2, Int3, Int4, UInt2, UInt3, UInt4, Long2, Long3, Long4,
    Float, Float2, Float3, Float4, FloatQ, Float2x2, Float3x3, Float4x4,
    Double, Double2, Double3, Double4, DoubleQ, Double2x2, Double3x3, Double4x4,
    Color, Color32, String,
}

// Elements.Core GetNiceName: C# keyword aliases for primitives, the engine type name otherwise. AnimJ files use these.
#[rustfmt::skip]
const ENGINE_NAMES: [&str; 40] = [
    "bool", "bool2", "bool3", "bool4",
    "byte", "ushort", "uint", "ulong", "sbyte", "short", "int", "long",
    "int2", "int3", "int4", "uint2", "uint3", "uint4", "long2", "long3", "long4",
    "float", "float2", "float3", "float4", "floatQ", "float2x2", "float3x3", "float4x4",
    "double", "double2", "double3", "double4", "doubleQ", "double2x2", "double3x3", "double4x4",
    "color", "color32", "string",
];

const ALL: [ElementType; 40] = {
    use ElementType::*;
    [
        Bool, Bool2, Bool3, Bool4, Byte, UShort, UInt, ULong, SByte, Short, Int, Long, Int2, Int3,
        Int4, UInt2, UInt3, UInt4, Long2, Long3, Long4, Float, Float2, Float3, Float4, FloatQ,
        Float2x2, Float3x3, Float4x4, Double, Double2, Double3, Double4, DoubleQ, Double2x2,
        Double3x3, Double4x4, Color, Color32, String,
    ]
};

impl ElementType {
    pub const COUNT: usize = ALL.len();

    pub fn all() -> &'static [ElementType] {
        &ALL
    }

    pub fn engine_name(self) -> &'static str {
        ENGINE_NAMES[self as usize]
    }

    pub fn from_engine_name(name: &str) -> Result<Self> {
        ENGINE_NAMES
            .iter()
            .position(|candidate| *candidate == name)
            .map(|index| ALL[index])
            .ok_or_else(|| not_supported(format!("'{name}' is not an AnimX element type.")))
    }

    pub fn from_index(index: usize) -> Result<Self> {
        ALL.get(index).copied().ok_or_else(|| {
            invalid_data(format!(
                "Element type index {index} is outside the AnimX table."
            ))
        })
    }

    // Matrices have no JSON constructor, so an AnimJ file cannot carry them.
    pub fn has_json_form(self) -> bool {
        crate::with_element_type!(self, T => <T as Element>::HAS_JSON_FORM)
    }
}

// The Rust form of the .NET visitor: runs `$body` with `$alias` naming the Rust type of the element type.
#[macro_export]
macro_rules! with_element_type {
    ($element_type:expr, $alias:ident => $body:expr) => {{
        use $crate::values::*;
        match $element_type {
            ElementType::Bool => {
                type $alias = bool;
                $body
            }
            ElementType::Bool2 => {
                type $alias = Bool2;
                $body
            }
            ElementType::Bool3 => {
                type $alias = Bool3;
                $body
            }
            ElementType::Bool4 => {
                type $alias = Bool4;
                $body
            }
            ElementType::Byte => {
                type $alias = u8;
                $body
            }
            ElementType::UShort => {
                type $alias = u16;
                $body
            }
            ElementType::UInt => {
                type $alias = u32;
                $body
            }
            ElementType::ULong => {
                type $alias = u64;
                $body
            }
            ElementType::SByte => {
                type $alias = i8;
                $body
            }
            ElementType::Short => {
                type $alias = i16;
                $body
            }
            ElementType::Int => {
                type $alias = i32;
                $body
            }
            ElementType::Long => {
                type $alias = i64;
                $body
            }
            ElementType::Int2 => {
                type $alias = Int2;
                $body
            }
            ElementType::Int3 => {
                type $alias = Int3;
                $body
            }
            ElementType::Int4 => {
                type $alias = Int4;
                $body
            }
            ElementType::UInt2 => {
                type $alias = UInt2;
                $body
            }
            ElementType::UInt3 => {
                type $alias = UInt3;
                $body
            }
            ElementType::UInt4 => {
                type $alias = UInt4;
                $body
            }
            ElementType::Long2 => {
                type $alias = Long2;
                $body
            }
            ElementType::Long3 => {
                type $alias = Long3;
                $body
            }
            ElementType::Long4 => {
                type $alias = Long4;
                $body
            }
            ElementType::Float => {
                type $alias = f32;
                $body
            }
            ElementType::Float2 => {
                type $alias = Float2;
                $body
            }
            ElementType::Float3 => {
                type $alias = Float3;
                $body
            }
            ElementType::Float4 => {
                type $alias = Float4;
                $body
            }
            ElementType::FloatQ => {
                type $alias = FloatQ;
                $body
            }
            ElementType::Float2x2 => {
                type $alias = Float2x2;
                $body
            }
            ElementType::Float3x3 => {
                type $alias = Float3x3;
                $body
            }
            ElementType::Float4x4 => {
                type $alias = Float4x4;
                $body
            }
            ElementType::Double => {
                type $alias = f64;
                $body
            }
            ElementType::Double2 => {
                type $alias = Double2;
                $body
            }
            ElementType::Double3 => {
                type $alias = Double3;
                $body
            }
            ElementType::Double4 => {
                type $alias = Double4;
                $body
            }
            ElementType::DoubleQ => {
                type $alias = DoubleQ;
                $body
            }
            ElementType::Double2x2 => {
                type $alias = Double2x2;
                $body
            }
            ElementType::Double3x3 => {
                type $alias = Double3x3;
                $body
            }
            ElementType::Double4x4 => {
                type $alias = Double4x4;
                $body
            }
            ElementType::Color => {
                type $alias = Color;
                $body
            }
            ElementType::Color32 => {
                type $alias = Color32;
                $body
            }
            ElementType::String => {
                type $alias = Option<String>;
                $body
            }
        }
    }};
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_type_maps_to_the_rust_type_of_the_same_index() {
        for (index, element_type) in ElementType::all().iter().enumerate() {
            assert_eq!(index, *element_type as usize);
            let reported =
                crate::with_element_type!(*element_type, T => <T as Element>::ELEMENT_TYPE);
            assert_eq!(*element_type, reported);
            assert_eq!(
                *element_type,
                ElementType::from_engine_name(element_type.engine_name()).unwrap()
            );
        }
        assert!(ElementType::from_index(40).is_err());
    }
}
