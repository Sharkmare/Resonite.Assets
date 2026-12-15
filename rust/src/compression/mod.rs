pub mod brotli_stream;
pub mod lz4_chunks;
pub mod lz4_high_compression;
pub mod lzma_envelope;

use crate::error::{invalid_data, Result};

// The body encoding shared by MeshX and AnimX (MeshX.Encoding, AnimX.Encoding).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum AssetEncoding {
    Plain = 0,
    Lz4 = 1,
    Lzma = 2,
}

impl AssetEncoding {
    // MeshX and AnimX cast the stored value to this byte enum, so only its low byte counts.
    pub fn from_stored(value: u64) -> Result<Self> {
        match value as u8 {
            0 => Ok(Self::Plain),
            1 => Ok(Self::Lz4),
            2 => Ok(Self::Lzma),
            _ => Err(invalid_data(format!("Unknown body encoding {value}."))),
        }
    }

    pub fn name(self) -> &'static str {
        match self {
            Self::Plain => "plain",
            Self::Lz4 => "lz4",
            Self::Lzma => "lzma",
        }
    }
}

pub fn write_payload(output: &mut Vec<u8>, body: &[u8], encoding: AssetEncoding) -> Result<()> {
    match encoding {
        AssetEncoding::Plain => output.extend_from_slice(body),
        AssetEncoding::Lz4 => lz4_chunks::compress(body, output),
        AssetEncoding::Lzma => lzma_envelope::compress(body, output)?,
    }
    Ok(())
}

pub fn read_payload(input: &[u8], encoding: AssetEncoding) -> Result<Vec<u8>> {
    match encoding {
        AssetEncoding::Plain => Ok(input.to_vec()),
        AssetEncoding::Lz4 => lz4_chunks::decompress(input),
        AssetEncoding::Lzma => lzma_envelope::decompress(input),
    }
}
