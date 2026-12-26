use std::io::{Read, Write};

use lzma_rust2::{EncodeMode, LzmaOptions, LzmaReader, LzmaWriter, MfType};

use crate::binary::{ByteReader, ByteWriter};
use crate::error::{invalid_data, Result};

// Elements.Core LZMAHelper's settings, though lzma-rust2's bytes differ and decode the same.
const DICTIONARY_BYTES: u32 = 1 << 21;
const LITERAL_CONTEXT_BITS: u32 = 3;
const LITERAL_POSITION_BITS: u32 = 0;
const POSITION_BITS: u32 = 2;
const FAST_BYTES: u32 = 32;
const PROPERTY_BYTES: usize = 5;
// The header's raw length is untrusted, so the output grows past this as it decodes.
const INITIAL_BYTES: usize = 1 << 22;

// System.Array.MaxLength: the largest buffer the engine can decode into.
const MAX_RAW_LENGTH: i64 = 0x7FFF_FFC7;

pub fn compress(raw: &[u8], output: &mut Vec<u8>) -> Result<()> {
    let options = LzmaOptions::new(
        DICTIONARY_BYTES,
        LITERAL_CONTEXT_BITS,
        LITERAL_POSITION_BITS,
        POSITION_BITS,
        EncodeMode::Normal,
        FAST_BYTES,
        MfType::Bt4,
        0,
    );
    let mut writer = LzmaWriter::new_no_header(Vec::new(), &options, false)?;
    let properties = writer.props();
    writer.write_all(raw)?;
    let packed = writer.finish()?;

    output.write_u8(properties);
    output.write_u32(DICTIONARY_BYTES);
    output.write_i64(raw.len() as i64);
    output.write_i64(packed.len() as i64);
    output.extend_from_slice(&packed);
    Ok(())
}

pub fn decompress(input: &[u8]) -> Result<Vec<u8>> {
    let mut reader = ByteReader::new(input);
    let properties: [u8; PROPERTY_BYTES] = reader.read_array()?;
    let raw_length = reader.read_i64()?;
    let stored_length = reader.read_i64()?;
    if !(0..=MAX_RAW_LENGTH).contains(&raw_length) {
        return Err(invalid_data(format!(
            "LZMA raw length {raw_length} is out of range."
        )));
    }
    let stream = reader.remaining();
    let stream = usize::try_from(stored_length)
        .ok()
        .and_then(|length| stream.get(..length))
        .ok_or_else(|| {
            invalid_data(format!(
                "LZMA stored length {stored_length} does not fit the {} bytes that follow.",
                stream.len()
            ))
        })?;
    let dictionary_bytes =
        u32::from_le_bytes([properties[1], properties[2], properties[3], properties[4]]);
    let mut decoder = LzmaReader::new_with_props(
        stream,
        raw_length as u64,
        properties[0],
        dictionary_bytes,
        None,
    )?;
    let mut output = Vec::with_capacity((raw_length as usize).min(INITIAL_BYTES));
    decoder.read_to_end(&mut output)?;
    if output.len() as i64 != raw_length {
        return Err(invalid_data(format!(
            "LZMA stream decodes to {} bytes, its header says {raw_length}.",
            output.len()
        )));
    }
    Ok(output)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trips_and_records_both_lengths() {
        let data = "Resonite ".repeat(500).into_bytes();
        let mut packed = Vec::new();
        compress(&data, &mut packed).unwrap();

        assert_eq!(
            data.len() as i64,
            i64::from_le_bytes(packed[5..13].try_into().unwrap())
        );
        assert_eq!(
            packed.len() as i64 - 21,
            i64::from_le_bytes(packed[13..21].try_into().unwrap())
        );
        assert_eq!(0x5D, packed[0]);
        assert_eq!(data, decompress(&packed).unwrap());
    }

    #[test]
    fn empty_input_round_trips() {
        let mut packed = Vec::new();
        compress(&[], &mut packed).unwrap();
        assert!(decompress(&packed).unwrap().is_empty());
    }
}
