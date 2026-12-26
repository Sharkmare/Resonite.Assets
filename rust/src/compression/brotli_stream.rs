use std::io::Write;

use brotli::{BrotliResult, BrotliState, HeapAlloc, HuffmanCode};

use crate::error::{invalid_data, Result};

// Elements.Core DataTreeConverter.ToBRSON: quality 9 through .NET's BrotliStream (22-bit window).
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

// Hands every decoded chunk to the sink, and refuses bytes after the stream's end.
pub fn decompress(input: &[u8], mut sink: impl FnMut(&[u8]) -> Result<()>) -> Result<()> {
    let mut state = BrotliState::new(
        HeapAlloc::<u8>::new(0),
        HeapAlloc::<u32>::new(0),
        HeapAlloc::<HuffmanCode>::new(HuffmanCode::default()),
    );
    let mut chunk = vec![0u8; BUFFER_BYTES];
    let (mut available_in, mut input_offset, mut total) = (input.len(), 0, 0);
    loop {
        let (mut available_out, mut output_offset) = (chunk.len(), 0);
        let result = brotli::BrotliDecompressStream(
            &mut available_in,
            &mut input_offset,
            input,
            &mut available_out,
            &mut output_offset,
            &mut chunk,
            &mut total,
            &mut state,
        );
        sink(&chunk[..output_offset])?;
        match result {
            BrotliResult::NeedsMoreOutput => {}
            BrotliResult::ResultSuccess if available_in == 0 => return Ok(()),
            BrotliResult::ResultSuccess => {
                return Err(invalid_data(format!(
                    "Brotli stream does not decode: {available_in} bytes follow its end."
                )))
            }
            BrotliResult::NeedsMoreInput => {
                return Err(invalid_data(
                    "Brotli stream does not decode: it is cut short.",
                ))
            }
            BrotliResult::ResultFailure => {
                return Err(invalid_data("Brotli stream does not decode."))
            }
        }
    }
}
