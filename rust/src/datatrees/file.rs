use std::path::Path;

use crate::binary::{ByteReader, ByteWriter};
use crate::compression::{brotli_stream, lz4_chunks, lzma_envelope, stated_capacity};
use crate::datatrees::{bson, DataTreeDictionary};
use crate::error::{invalid_data, not_supported, Error, Result};

pub const MAGIC: &[u8; 4] = b"FrDT";
pub const VERSION: i32 = 0;

// DataTreeConverter.Compression, where None is part of the enum but the engine reads no such file.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum DataTreeCompression {
    None = 0,
    Lz4 = 1,
    Lzma = 2,
    Brotli = 3,
}

impl DataTreeCompression {
    fn from_stored(value: u64) -> Option<Self> {
        match value {
            0 => Some(Self::None),
            1 => Some(Self::Lz4),
            2 => Some(Self::Lzma),
            3 => Some(Self::Brotli),
            _ => None,
        }
    }
}

pub fn headerless_compression_for(path: impl AsRef<Path>) -> Option<DataTreeCompression> {
    let extension = path.as_ref().extension()?.to_str()?.to_ascii_lowercase();
    match extension.as_str() {
        "lz4bson" => Some(DataTreeCompression::Lz4),
        "7zbson" => Some(DataTreeCompression::Lzma),
        "brson" => Some(DataTreeCompression::Brotli),
        _ => None,
    }
}

pub fn read_file(path: impl AsRef<Path>) -> Result<DataTreeDictionary> {
    let path = path.as_ref();
    read(&std::fs::read(path)?, headerless_compression_for(path))
}

pub fn read(
    input: &[u8],
    headerless_compression: Option<DataTreeCompression>,
) -> Result<DataTreeDictionary> {
    bson::read(&read_bson(input, headerless_compression)?.0)
}

pub fn read_bson(
    input: &[u8],
    headerless_compression: Option<DataTreeCompression>,
) -> Result<(Vec<u8>, DataTreeCompression)> {
    let (compression, body) = match read_header(input)? {
        Some(header) => header,
        None => {
            let compression = headerless_compression.ok_or_else(|| {
                invalid_data("No FrDT header, and no compression was given for a headerless file.")
            })?;
            (Some(compression), input)
        }
    };
    let bson = match compression {
        Some(DataTreeCompression::Lz4) => lz4_chunks::decompress(body)?,
        Some(DataTreeCompression::Lzma) => lzma_envelope::decompress(body)?,
        Some(DataTreeCompression::Brotli) => decompress_brotli(body)?,
        _ => {
            return Err(not_supported(format!(
                "The engine reads no data tree stored as {}.",
                describe(compression)
            )))
        }
    };
    Ok((bson, compression.expect("matched above")))
}

pub fn write(root: &DataTreeDictionary, compression: DataTreeCompression) -> Result<Vec<u8>> {
    write_bson(&bson::write(root)?, compression)
}

pub fn write_file(
    path: impl AsRef<Path>,
    root: &DataTreeDictionary,
    compression: DataTreeCompression,
) -> Result<()> {
    std::fs::write(path, write(root, compression)?)?;
    Ok(())
}

pub fn write_bson(bson: &[u8], compression: DataTreeCompression) -> Result<Vec<u8>> {
    let mut output = MAGIC.to_vec();
    output.write_i32(VERSION);
    output.write_var_uint(compression as u64);
    match compression {
        DataTreeCompression::Lz4 => lz4_chunks::compress(bson, &mut output),
        DataTreeCompression::Lzma => lzma_envelope::compress(bson, &mut output)?,
        DataTreeCompression::Brotli => brotli_stream::compress(bson, &mut output)?,
        DataTreeCompression::None => {
            return Err(not_supported(
                "The engine reads no data tree stored as None.",
            ))
        }
    }
    Ok(output)
}

fn describe(compression: Option<DataTreeCompression>) -> String {
    compression.map_or_else(
        || "an unknown compression".to_owned(),
        |known| format!("{known:?}"),
    )
}

type Header<'a> = (Option<DataTreeCompression>, &'a [u8]);

fn read_header(input: &[u8]) -> Result<Option<Header<'_>>> {
    if !input.starts_with(MAGIC) {
        return Ok(None);
    }
    let mut reader = ByteReader::new(&input[MAGIC.len()..]);
    let version = reader.read_i32()?;
    if version > VERSION {
        return Err(not_supported(format!(
            "FrDT version {version} is newer than the supported {VERSION}."
        )));
    }
    if version < VERSION {
        return Err(invalid_data(format!(
            "FrDT version {version} at byte {} is not the supported {VERSION}.",
            MAGIC.len()
        )));
    }
    let stated = reader.read_var_uint()?;
    let compression = DataTreeCompression::from_stored(stated);
    if compression.is_none() {
        return Err(not_supported(format!(
            "The engine reads no data tree stored as {stated}."
        )));
    }
    Ok(Some((compression, reader.remaining())))
}

// Brotli stores no length, but BSON opens with its own, which bounds what is kept.
fn decompress_brotli(input: &[u8]) -> Result<Vec<u8>> {
    let mut bson = Vec::new();
    let mut length = None;
    let mut total = 0u64;
    brotli_stream::decompress(input, |chunk| {
        total += chunk.len() as u64;
        let room = length.map_or(chunk.len(), |known: usize| known - bson.len());
        bson.extend_from_slice(&chunk[..room.min(chunk.len())]);
        if length.is_none() && bson.len() >= 4 {
            let stated = i32::from_le_bytes([bson[0], bson[1], bson[2], bson[3]]);
            if stated < 4 {
                return Err(invalid_data(format!(
                    "BSON document length {stated} is shorter than its own prefix."
                )));
            }
            length = Some(stated as usize);
            bson.truncate(stated as usize);
            let whole = stated_capacity(stated as u64, input.len());
            bson.reserve_exact(whole.saturating_sub(bson.len()));
        }
        Ok(())
    })?;
    let Some(length) = length else {
        return Err(Error::EndOfStream);
    };
    if total < length as u64 {
        return Err(invalid_data(format!(
            "BSON document length {length} runs past the {total} bytes the Brotli stream holds."
        )));
    }
    if total > length as u64 {
        return Err(invalid_data(format!(
            "{} bytes follow the BSON document.",
            total - length as u64
        )));
    }
    Ok(bson)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::datatrees::DataTreeNode;
    use crate::error::Error;

    fn tree() -> DataTreeDictionary {
        let mut root = DataTreeDictionary::new();
        root.set("Name", DataTreeNode::String("Crate".repeat(50)));
        root
    }

    #[test]
    fn every_compression_round_trips_with_a_header() {
        for compression in [
            DataTreeCompression::Lz4,
            DataTreeCompression::Lzma,
            DataTreeCompression::Brotli,
        ] {
            let written = write(&tree(), compression).unwrap();
            assert!(written.starts_with(MAGIC));
            assert_eq!(tree(), read(&written, None).unwrap());
        }
    }

    #[test]
    fn a_headerless_file_needs_its_compression() {
        let bson = bson::write(&tree()).unwrap();
        let mut packed = Vec::new();
        lz4_chunks::compress(&bson, &mut packed);
        assert!(matches!(read(&packed, None), Err(Error::InvalidData(_))));
        assert_eq!(
            tree(),
            read(&packed, Some(DataTreeCompression::Lz4)).unwrap()
        );
    }

    #[test]
    fn refuses_uncompressed_files() {
        let mut file = MAGIC.to_vec();
        file.write_i32(0);
        file.write_var_uint(0);
        file.extend(bson::write(&tree()).unwrap());
        assert!(matches!(read(&file, None), Err(Error::NotSupported(_))));
        assert!(matches!(
            write(&tree(), DataTreeCompression::None),
            Err(Error::NotSupported(_))
        ));
    }
}
