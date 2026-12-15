use std::io::{Read, Write};

use crate::error::Result;

// Elements.Core DataTreeConverter.ToBRSON: quality 9 through .NET's BrotliStream, whose window is 22 bits.
pub const QUALITY: u32 = 9;
const WINDOW_BITS: u32 = 22;
const BUFFER_BYTES: usize = 1 << 16;

pub fn compress(raw: &[u8], output: &mut Vec<u8>) -> Result<()> {
    let mut writer = brotli::CompressorWriter::new(output, BUFFER_BYTES, QUALITY, WINDOW_BITS);
    writer.write_all(raw)?;
    // into_inner closes the stream with its final block.
    writer.into_inner();
    Ok(())
}

pub fn decompressor(input: &[u8]) -> impl Read + '_ {
    brotli::Decompressor::new(input, BUFFER_BYTES)
}
