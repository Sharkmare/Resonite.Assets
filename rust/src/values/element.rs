use std::fmt::Debug;

use crate::binary::{ByteReader, ByteWriter};
use crate::error::{invalid_data, invalid_operation, not_supported, Result};
use crate::json::Json;
use crate::values::ElementType;

pub trait Element: Clone + Debug + Default + PartialEq + 'static {
    const ELEMENT_TYPE: ElementType;
    const HAS_JSON_FORM: bool = true;

    fn read(reader: &mut ByteReader) -> Result<Self>;
    fn write(&self, output: &mut Vec<u8>) -> Result<()>;
    fn from_json(json: &Json) -> Result<Self>;
    fn to_json(&self) -> Result<Json>;

    // Raw and discrete tracks store strings as nullable, and other types code the same in all kinds.
    fn read_nullable(reader: &mut ByteReader) -> Result<Self> {
        Self::read(reader)
    }

    fn write_nullable(&self, output: &mut Vec<u8>) -> Result<()> {
        self.write(output)
    }
}

pub trait Component: Element + Copy {
    // Bool vectors pack their components into one flags byte.
    const PACKS_AS_FLAG: bool = false;

    fn to_flag(self) -> bool {
        false
    }

    fn from_flag(_bit: bool) -> Self {
        Self::default()
    }

    // color and color32 default a missing alpha to opaque in their JSON constructors.
    fn opaque() -> Self {
        Self::default()
    }
}

macro_rules! integer_elements {
    ($($type:ty => $element:ident),+ $(,)?) => {$(
        impl Element for $type {
            const ELEMENT_TYPE: ElementType = ElementType::$element;

            fn read(reader: &mut ByteReader) -> Result<Self> {
                Ok(<$type>::from_le_bytes(reader.read_array()?))
            }

            fn write(&self, output: &mut Vec<u8>) -> Result<()> {
                output.extend_from_slice(&self.to_le_bytes());
                Ok(())
            }

            fn from_json(json: &Json) -> Result<Self> {
                let (wide, text) = json_integer(json, Self::ELEMENT_TYPE)?;
                <$type>::try_from(wide).map_err(|_| does_not_fit(text, Self::ELEMENT_TYPE))
            }

            fn to_json(&self) -> Result<Json> {
                Ok(Json::integer(*self))
            }
        }
    )+};
}

integer_elements!(
    u8 => Byte, u16 => UShort, u32 => UInt, u64 => ULong,
    i8 => SByte, i16 => Short, i32 => Int, i64 => Long,
);

impl Component for i32 {}
impl Component for u32 {}
impl Component for i64 {}

impl Component for u8 {
    fn opaque() -> Self {
        u8::MAX
    }
}

// Utf8JsonReader's GetInt32 and kin: integer text only, no fraction or exponent.
fn json_integer(json: &Json, element: ElementType) -> Result<(i128, &str)> {
    match json {
        Json::Number(text) if !text.contains(['.', 'e', 'E']) => text
            .parse::<i128>()
            .map(|wide| (wide, text.as_str()))
            .map_err(|_| does_not_fit(text, element)),
        Json::Number(text) => Err(invalid_data(format!("{text} is not an integer."))),
        other => Err(invalid_data(format!(
            "Expected an integer, found {}.",
            describe(other)
        ))),
    }
}

fn does_not_fit(text: &str, element: ElementType) -> crate::error::Error {
    invalid_data(format!("{text} does not fit {}.", element.engine_name()))
}

macro_rules! float_elements {
    ($($type:ty => $element:ident, $to_json:ident),+ $(,)?) => {$(
        impl Element for $type {
            const ELEMENT_TYPE: ElementType = ElementType::$element;

            fn read(reader: &mut ByteReader) -> Result<Self> {
                Ok(<$type>::from_le_bytes(reader.read_array()?))
            }

            fn write(&self, output: &mut Vec<u8>) -> Result<()> {
                output.extend_from_slice(&self.to_le_bytes());
                Ok(())
            }

            // GetSingle and GetDouble refuse text that overflows to infinity.
            fn from_json(json: &Json) -> Result<Self> {
                match json {
                    Json::Number(text) => text
                        .parse::<$type>()
                        .ok()
                        .filter(|value| value.is_finite())
                        .ok_or_else(|| invalid_data(format!("{text} is not a finite {}.", Self::ELEMENT_TYPE.engine_name()))),
                    other => Err(invalid_data(format!("Expected a number, found {}.", describe(other)))),
                }
            }

            fn to_json(&self) -> Result<Json> {
                if !self.is_finite() {
                    let shown = if self.is_nan() { "NaN" } else if *self > 0.0 { "Infinity" } else { "-Infinity" };
                    return Err(not_supported(format!("{shown} cannot be written to AnimJ.")));
                }
                Json::$to_json(*self)
            }
        }
    )+};
}

float_elements!(f32 => Float, float32, f64 => Double, float64);

impl Component for f32 {
    fn opaque() -> Self {
        1.0
    }
}

impl Component for f64 {}

impl Element for bool {
    const ELEMENT_TYPE: ElementType = ElementType::Bool;

    fn read(reader: &mut ByteReader) -> Result<Self> {
        reader.read_bool()
    }

    fn write(&self, output: &mut Vec<u8>) -> Result<()> {
        output.write_bool(*self);
        Ok(())
    }

    fn from_json(json: &Json) -> Result<Self> {
        match json {
            Json::Bool(flag) => Ok(*flag),
            other => Err(invalid_data(format!(
                "Expected true or false, found {}.",
                describe(other)
            ))),
        }
    }

    fn to_json(&self) -> Result<Json> {
        Ok(Json::Bool(*self))
    }
}

impl Component for bool {
    const PACKS_AS_FLAG: bool = true;

    fn to_flag(self) -> bool {
        self
    }

    fn from_flag(bit: bool) -> Self {
        bit
    }
}

// Plain coding refuses null as BinaryWriter does, nullable coding follows WriteNullable.
impl Element for Option<String> {
    const ELEMENT_TYPE: ElementType = ElementType::String;

    fn read(reader: &mut ByteReader) -> Result<Self> {
        Ok(Some(reader.read_string()?))
    }

    fn write(&self, output: &mut Vec<u8>) -> Result<()> {
        let text = self.as_deref().ok_or_else(|| {
            invalid_operation(
                "A null string cannot be stored; BinaryWriter refuses it in the engine too.",
            )
        })?;
        output.write_string(text);
        Ok(())
    }

    fn read_nullable(reader: &mut ByteReader) -> Result<Self> {
        if reader.read_bool()? {
            Self::read(reader)
        } else {
            Ok(None)
        }
    }

    fn write_nullable(&self, output: &mut Vec<u8>) -> Result<()> {
        output.write_bool(self.is_some());
        if let Some(text) = self {
            output.write_string(text);
        }
        Ok(())
    }

    fn from_json(json: &Json) -> Result<Self> {
        match json {
            Json::String(text) => Ok(Some(text.clone())),
            Json::Null => Ok(None),
            other => Err(invalid_data(format!(
                "Expected a string, found {}.",
                describe(other)
            ))),
        }
    }

    fn to_json(&self) -> Result<Json> {
        Ok(self
            .as_ref()
            .map_or(Json::Null, |text| Json::string(text.as_str())))
    }
}

fn describe(json: &Json) -> &'static str {
    json.kind_name()
}

pub struct Layout {
    pub names: &'static [&'static str],
    pub has_json_form: bool,
    pub opaque_alpha: bool,
}

impl Layout {
    pub const XY: Layout = Layout::vector(&["x", "y"]);
    pub const XYZ: Layout = Layout::vector(&["x", "y", "z"]);
    pub const XYZW: Layout = Layout::vector(&["x", "y", "z", "w"]);
    pub const RGBA: Layout = Layout {
        names: &["r", "g", "b", "a"],
        has_json_form: true,
        opaque_alpha: true,
    };
    // Elements.Core matrices have no JSON constructor, so System.Text.Json cannot read them in AnimJ.
    pub const MATRIX2: Layout = Layout::matrix(&["m00", "m01", "m10", "m11"]);
    pub const MATRIX3: Layout = Layout::matrix(&[
        "m00", "m01", "m02", "m10", "m11", "m12", "m20", "m21", "m22",
    ]);
    pub const MATRIX4: Layout = Layout::matrix(&[
        "m00", "m01", "m02", "m03", "m10", "m11", "m12", "m13", "m20", "m21", "m22", "m23", "m30",
        "m31", "m32", "m33",
    ]);

    const fn vector(names: &'static [&'static str]) -> Layout {
        Layout {
            names,
            has_json_form: true,
            opaque_alpha: false,
        }
    }

    const fn matrix(names: &'static [&'static str]) -> Layout {
        Layout {
            names,
            has_json_form: false,
            opaque_alpha: false,
        }
    }
}

pub trait Composite: Copy + Default {
    type Part: Component;
    const LAYOUT: Layout;

    fn part(&self, index: usize) -> Self::Part;
    fn try_from_parts(next: impl FnMut(usize) -> Result<Self::Part>) -> Result<Self>;
}

pub(crate) fn read_composite<C: Composite>(reader: &mut ByteReader) -> Result<C> {
    if C::Part::PACKS_AS_FLAG {
        let flags = reader.read_u8()?;
        C::try_from_parts(|index| Ok(C::Part::from_flag(flags & (1 << index) != 0)))
    } else {
        C::try_from_parts(|_| C::Part::read(reader))
    }
}

pub(crate) fn write_composite<C: Composite>(value: &C, output: &mut Vec<u8>) -> Result<()> {
    let count = C::LAYOUT.names.len();
    if C::Part::PACKS_AS_FLAG {
        let flags = (0..count).fold(0u8, |flags, index| {
            flags | (u8::from(value.part(index).to_flag()) << index)
        });
        output.write_u8(flags);
        return Ok(());
    }
    for index in 0..count {
        value.part(index).write(output)?;
    }
    Ok(())
}

pub(crate) fn composite_from_json<C: Composite>(json: &Json) -> Result<C> {
    require_json_form::<C>()?;
    if !matches!(json, Json::Object(_)) {
        return Err(invalid_data(format!(
            "Expected an object, found {}.",
            describe(json)
        )));
    }
    let names = C::LAYOUT.names;
    C::try_from_parts(|index| match json.get(names[index]) {
        Some(part) => C::Part::from_json(part).map_err(|error| error.within(names[index])),
        None if C::LAYOUT.opaque_alpha && index == names.len() - 1 => Ok(C::Part::opaque()),
        None => Ok(C::Part::default()),
    })
}

pub(crate) fn composite_to_json<C: Composite>(value: &C) -> Result<Json> {
    require_json_form::<C>()?;
    let names = C::LAYOUT.names;
    let properties = (0..names.len())
        .map(|index| Ok((names[index].to_owned(), value.part(index).to_json()?)))
        .collect::<Result<Vec<_>>>()?;
    Ok(Json::Object(properties))
}

fn require_json_form<C: Composite>() -> Result<()> {
    if C::LAYOUT.has_json_form {
        Ok(())
    } else {
        Err(not_supported(format!(
            "{} has no JSON form the engine can read.",
            std::any::type_name::<C>()
        )))
    }
}
