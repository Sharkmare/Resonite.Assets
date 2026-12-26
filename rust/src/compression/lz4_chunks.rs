use super::lz4_high_compression;
use crate::binary::{ByteReader, ByteWriter};
use crate::error::{invalid_data, Result};

pub const CHUNK_BYTES: usize = 1 << 20;

// One LZ4 sequence byte adds at most 255 bytes of output.
const MAX_EXPANSION: u64 = 255;
const EXPANSION_SLACK: u64 = 64;

const COMPRESSED_FLAG: u64 = 1;
const HIGH_COMPRESSION_FLAG: u64 = 2;

pub fn decompress(input: &[u8]) -> Result<Vec<u8>> {
    let mut reader = ByteReader::new(input);
    let mut output = Vec::new();
    for chunk_index in 0usize.. {
        if reader.is_at_end() {
            break;
        }
        let flags = reader.read_var_uint()?;
        if flags & !(COMPRESSED_FLAG | HIGH_COMPRESSION_FLAG) != 0 {
            return Err(invalid_data(format!(
                "LZ4 chunk flags {flags} ask for multiple passes, which LZ4Stream does not read."
            )));
        }
        let compressed = flags & COMPRESSED_FLAG != 0;
        let raw_length = reader.read_var_count()?;
        let stored_length = if compressed {
            reader.read_var_count()?
        } else {
            raw_length
        };
        let stored = reader
            .read_bytes(stored_length)
            .map_err(|_| invalid_data("LZ4 chunk is cut short."))?;
        if !compressed {
            output.extend_from_slice(stored);
            continue;
        }
        if raw_length as u64 > MAX_EXPANSION * stored_length as u64 + EXPANSION_SLACK {
            return Err(invalid_data(format!(
                "LZ4 chunk {chunk_index} of {stored_length} stored bytes cannot decode to {raw_length} bytes."
            )));
        }
        let start = output.len();
        output.resize(start + raw_length, 0);
        let decoded = lz4_flex::block::decompress_into(stored, &mut output[start..])
            .map_err(|error| invalid_data(format!("LZ4 chunk does not decode: {error}.")))?;
        if decoded != raw_length {
            return Err(invalid_data(format!(
                "LZ4 chunk decodes to {decoded} bytes, its header says {raw_length}."
            )));
        }
    }
    Ok(output)
}

// LZ4Stream stores a chunk raw when it does not fit in an output as long as the chunk.
pub fn compress(raw: &[u8], output: &mut Vec<u8>) {
    for chunk in raw.chunks(CHUNK_BYTES) {
        match lz4_high_compression::encode(
            chunk,
            chunk.len(),
            lz4_high_compression::DEFAULT_MAX_ATTEMPTS,
        ) {
            Some(compressed) if compressed.len() < chunk.len() => {
                output.write_var_uint(HIGH_COMPRESSION_FLAG | COMPRESSED_FLAG);
                output.write_var_uint(chunk.len() as u64);
                output.write_var_uint(compressed.len() as u64);
                output.extend_from_slice(&compressed);
            }
            _ => {
                output.write_var_uint(HIGH_COMPRESSION_FLAG);
                output.write_var_uint(chunk.len() as u64);
                output.extend_from_slice(chunk);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::Error;

    #[test]
    fn incompressible_chunk_is_stored_raw() {
        let noise: Vec<u8> = (0u32..64)
            .map(|index| (index.wrapping_mul(2_654_435_761) >> 24) as u8)
            .collect();
        let mut packed = Vec::new();
        compress(&noise, &mut packed);
        assert_eq!(HIGH_COMPRESSION_FLAG as u8, packed[0]);
        assert_eq!(noise, decompress(&packed).unwrap());
    }

    #[test]
    fn splits_into_one_mebibyte_chunks() {
        let data: Vec<u8> = (0..CHUNK_BYTES + 1000)
            .map(|index| (index % 251) as u8)
            .collect();
        let mut packed = Vec::new();
        compress(&data, &mut packed);
        assert_eq!(data, decompress(&packed).unwrap());
    }

    #[test]
    fn refuses_multi_pass_chunks() {
        assert!(matches!(
            decompress(&[0x07, 0x01, 0x01, 0x00]),
            Err(Error::InvalidData(_))
        ));
    }

    #[test]
    fn reads_high_compression_flagged_chunks() {
        assert_eq!(vec![9u8, 8, 7], decompress(&[0x02, 0x03, 9, 8, 7]).unwrap());
    }
}
