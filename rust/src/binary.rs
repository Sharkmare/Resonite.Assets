use crate::error::{invalid_data, Error, Result};

pub(crate) fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

pub(crate) fn u32_at(bytes: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes(bytes[offset..offset + 4].try_into().unwrap())
}

pub struct ByteReader<'a> {
    bytes: &'a [u8],
    position: usize,
}

impl<'a> ByteReader<'a> {
    pub fn new(bytes: &'a [u8]) -> Self {
        Self { bytes, position: 0 }
    }

    pub fn position(&self) -> usize {
        self.position
    }

    pub fn remaining(&self) -> &'a [u8] {
        &self.bytes[self.position..]
    }

    pub fn is_at_end(&self) -> bool {
        self.position >= self.bytes.len()
    }

    pub fn read_bytes(&mut self, count: usize) -> Result<&'a [u8]> {
        let end = self.position.checked_add(count).ok_or(Error::EndOfStream)?;
        let slice = self
            .bytes
            .get(self.position..end)
            .ok_or(Error::EndOfStream)?;
        self.position = end;
        Ok(slice)
    }

    pub fn read_array<const N: usize>(&mut self) -> Result<[u8; N]> {
        let mut array = [0u8; N];
        array.copy_from_slice(self.read_bytes(N)?);
        Ok(array)
    }

    pub fn read_u8(&mut self) -> Result<u8> {
        Ok(self.read_array::<1>()?[0])
    }

    pub fn read_bool(&mut self) -> Result<bool> {
        Ok(self.read_u8()? != 0)
    }

    pub fn read_i32(&mut self) -> Result<i32> {
        Ok(i32::from_le_bytes(self.read_array()?))
    }

    pub fn read_u32(&mut self) -> Result<u32> {
        Ok(u32::from_le_bytes(self.read_array()?))
    }

    pub fn read_i64(&mut self) -> Result<i64> {
        Ok(i64::from_le_bytes(self.read_array()?))
    }

    pub fn read_f32(&mut self) -> Result<f32> {
        Ok(f32::from_le_bytes(self.read_array()?))
    }

    pub fn read_var_uint(&mut self) -> Result<u64> {
        let start = self.position;
        let mut value = 0u64;
        let mut shift = 0;
        loop {
            let current = self.read_u8()?;
            if shift == 63 && current > 1 {
                return Err(invalid_data(format!(
                    "7-bit encoded integer at byte {start} is longer than 64 bits: its tenth byte is 0x{current:02X}."
                )));
            }
            value |= u64::from(current & 0x7F) << shift;
            shift += 7;
            if current & 0x80 == 0 {
                return Ok(value);
            }
        }
    }

    pub fn read_var_count(&mut self) -> Result<usize> {
        let start = self.position;
        let value = self.read_var_uint()?;
        if value > i32::MAX as u64 {
            return Err(invalid_data(format!(
                "Count {value} at byte {start} does not fit a 32-bit index."
            )));
        }
        Ok(value as usize)
    }

    // The engine stores a signed int as (ulong)value, so -1 is a ten-byte varint that (int) truncates.
    pub fn read_var_i32(&mut self) -> Result<i32> {
        let start = self.position;
        let value = self.read_var_uint()?;
        if value != (value as i32) as u64 {
            return Err(invalid_data(format!(
                "7-bit encoded integer {value} at byte {start} does not fit a signed 32-bit integer."
            )));
        }
        Ok(value as i32)
    }

    // BinaryReader.ReadString: a 7-bit encoded byte length, then UTF-8 with invalid sequences replaced.
    pub fn read_string(&mut self) -> Result<String> {
        let mut length = 0u32;
        for byte_index in 0..5 {
            let current = self.read_u8()?;
            if byte_index == 4 && current > 0x0F {
                return Err(invalid_data(
                    "Too many bytes in what should have been a 7-bit encoded integer.",
                ));
            }
            length |= u32::from(current & 0x7F) << (7 * byte_index);
            if current & 0x80 == 0 {
                break;
            }
        }
        if (length as i32) < 0 {
            return Err(invalid_data(format!(
                "BinaryReader encountered an invalid string length of {} characters.",
                length as i32
            )));
        }
        Ok(String::from_utf8_lossy(self.read_bytes(length as usize)?).into_owned())
    }
}

pub trait ByteWriter {
    fn write_u8(&mut self, value: u8);
    fn write_bool(&mut self, value: bool);
    fn write_i32(&mut self, value: i32);
    fn write_u32(&mut self, value: u32);
    fn write_i64(&mut self, value: i64);
    fn write_f32(&mut self, value: f32);
    fn write_var_uint(&mut self, value: u64);
    fn write_var_i32(&mut self, value: i32);
    fn write_string(&mut self, value: &str);
}

impl ByteWriter for Vec<u8> {
    fn write_u8(&mut self, value: u8) {
        self.push(value);
    }

    fn write_bool(&mut self, value: bool) {
        self.push(u8::from(value));
    }

    fn write_i32(&mut self, value: i32) {
        self.extend_from_slice(&value.to_le_bytes());
    }

    fn write_u32(&mut self, value: u32) {
        self.extend_from_slice(&value.to_le_bytes());
    }

    fn write_i64(&mut self, value: i64) {
        self.extend_from_slice(&value.to_le_bytes());
    }

    fn write_f32(&mut self, value: f32) {
        self.extend_from_slice(&value.to_le_bytes());
    }

    fn write_var_uint(&mut self, mut value: u64) {
        loop {
            let mut current = (value & 0x7F) as u8;
            value >>= 7;
            if value != 0 {
                current |= 0x80;
            }
            self.push(current);
            if value == 0 {
                return;
            }
        }
    }

    fn write_var_i32(&mut self, value: i32) {
        self.write_var_uint(value as i64 as u64);
    }

    fn write_string(&mut self, value: &str) {
        self.write_var_uint(value.len() as u64);
        self.extend_from_slice(value.as_bytes());
    }
}

// System.Enum.TryParse, which also takes an integer that names no member.
pub fn parse_enum_name(text: &str, names: &[&str], ignore_case: bool) -> Option<i64> {
    let trimmed = text.trim();
    let matches = |name: &&str| {
        if ignore_case {
            name.eq_ignore_ascii_case(trimmed)
        } else {
            *name == trimmed
        }
    };
    names
        .iter()
        .position(matches)
        .map(|index| index as i64)
        .or_else(|| trimmed.parse::<i64>().ok())
}

pub fn pack_flags(flags: &[bool]) -> u32 {
    flags.iter().enumerate().fold(0, |packed, (index, &set)| {
        packed | (u32::from(set) << index)
    })
}

pub fn take_flag(flags: &mut u64) -> bool {
    let set = *flags & 1 != 0;
    *flags >>= 1;
    set
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn seven_bit_integers_match_the_engine_encoding() {
        let cases: [(u64, &[u8]); 4] = [
            (0, &[0x00]),
            (127, &[0x7F]),
            (128, &[0x80, 0x01]),
            (
                u64::MAX,
                &[0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01],
            ),
        ];
        for (value, encoded) in cases {
            let mut written = Vec::new();
            written.write_var_uint(value);
            assert_eq!(encoded, written.as_slice());
            assert_eq!(value, ByteReader::new(encoded).read_var_uint().unwrap());
        }
    }

    #[test]
    fn minus_one_bone_index_is_ten_bytes_and_reads_back() {
        let mut written = Vec::new();
        written.write_var_i32(-1);
        assert_eq!(10, written.len());
        assert_eq!(-1, ByteReader::new(&written).read_var_i32().unwrap());
    }

    #[test]
    fn strings_carry_a_byte_length() {
        let mut written = Vec::new();
        written.write_string("Schl\u{fc}ssel");
        assert_eq!(10, written[0]);
        assert_eq!(
            "Schl\u{fc}ssel",
            ByteReader::new(&written).read_string().unwrap()
        );
    }
}
