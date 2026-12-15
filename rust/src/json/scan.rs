// Taken from ARGUS JSON (SS13 Research/tools/ARGUS JSON, MIT): lookup tables, branchless byte classes, and an SSE2 scan with a SWAR fallback.

const WHITESPACE_MASK: u64 = (1 << b' ') | (1 << b'\t') | (1 << b'\n') | (1 << b'\r');

static ESCAPED_BYTES: [u8; 256] = {
    let mut table = [0u8; 256];
    table[b'"' as usize] = b'"';
    table[b'\\' as usize] = b'\\';
    table[b'/' as usize] = b'/';
    table[b'b' as usize] = 0x08;
    table[b'f' as usize] = 0x0C;
    table[b'n' as usize] = b'\n';
    table[b'r' as usize] = b'\r';
    table[b't' as usize] = b'\t';
    table
};

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum ValueStart {
    Invalid,
    String,
    Object,
    Array,
    True,
    False,
    Null,
    Number,
}

static VALUE_STARTS: [ValueStart; 256] = {
    let mut table = [ValueStart::Invalid; 256];
    table[b'"' as usize] = ValueStart::String;
    table[b'{' as usize] = ValueStart::Object;
    table[b'[' as usize] = ValueStart::Array;
    table[b't' as usize] = ValueStart::True;
    table[b'f' as usize] = ValueStart::False;
    table[b'n' as usize] = ValueStart::Null;
    table[b'-' as usize] = ValueStart::Number;
    let mut digit = b'0';
    while digit <= b'9' {
        table[digit as usize] = ValueStart::Number;
        digit += 1;
    }
    table
};

#[inline(always)]
pub fn is_whitespace(byte: u8) -> bool {
    byte <= b' ' && (WHITESPACE_MASK >> byte) & 1 != 0
}

#[inline(always)]
pub fn is_digit(byte: u8) -> bool {
    byte.wrapping_sub(b'0') < 10
}

#[inline(always)]
pub fn value_start(byte: u8) -> ValueStart {
    VALUE_STARTS[byte as usize]
}

// The byte a one-letter escape stands for, or None for `u` and for letters JSON does not define.
#[inline(always)]
pub fn escaped_byte(letter: u8) -> Option<u8> {
    match ESCAPED_BYTES[letter as usize] {
        0 => None,
        byte => Some(byte),
    }
}

#[inline(always)]
pub fn hex_digit_value(byte: u8) -> Option<u32> {
    let lower = byte | 0x20;
    if is_digit(byte) {
        Some((byte - b'0') as u32)
    } else if (b'a'..=b'f').contains(&lower) {
        Some((lower - b'a' + 10) as u32)
    } else {
        None
    }
}

// Bytes before the first quote, backslash or control character.
#[inline]
pub fn plain_string_run(bytes: &[u8]) -> usize {
    #[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
    {
        if bytes.len() >= 16 && std::is_x86_feature_detected!("sse2") {
            // SAFETY: SSE2 is present, and the scan reads only whole 16-byte blocks inside `bytes`.
            return unsafe { plain_string_run_sse2(bytes) };
        }
    }
    plain_string_run_swar(bytes)
}

#[inline(always)]
fn ends_plain_run(byte: u8) -> bool {
    byte == b'"' || byte == b'\\' || byte < 0x20
}

#[cfg(any(target_arch = "x86", target_arch = "x86_64"))]
#[target_feature(enable = "sse2")]
unsafe fn plain_string_run_sse2(bytes: &[u8]) -> usize {
    #[cfg(target_arch = "x86")]
    use std::arch::x86::*;
    #[cfg(target_arch = "x86_64")]
    use std::arch::x86_64::*;
    let quote = _mm_set1_epi8(b'"' as i8);
    let backslash = _mm_set1_epi8(b'\\' as i8);
    let space = _mm_set1_epi8(b' ' as i8);
    let mut offset = 0;
    while offset + 16 <= bytes.len() {
        let block = _mm_loadu_si128(bytes.as_ptr().add(offset) as *const __m128i);
        let at_most_space = _mm_cmpeq_epi8(_mm_max_epu8(block, space), space);
        let control = _mm_andnot_si128(_mm_cmpeq_epi8(block, space), at_most_space);
        let stops = _mm_or_si128(
            _mm_or_si128(
                _mm_cmpeq_epi8(block, quote),
                _mm_cmpeq_epi8(block, backslash),
            ),
            control,
        );
        let mask = _mm_movemask_epi8(stops) as u32;
        if mask != 0 {
            return offset + mask.trailing_zeros() as usize;
        }
        offset += 16;
    }
    offset + plain_string_run_swar(&bytes[offset..])
}

fn plain_string_run_swar(bytes: &[u8]) -> usize {
    const ONES: u64 = 0x0101_0101_0101_0101;
    const HIGH_BITS: u64 = 0x8080_8080_8080_8080;
    let has_byte = |word: u64, target: u8| {
        let difference = word ^ (ONES * target as u64);
        difference.wrapping_sub(ONES) & !difference & HIGH_BITS != 0
    };
    let mut offset = 0;
    while offset + 8 <= bytes.len() {
        let word = u64::from_le_bytes(bytes[offset..offset + 8].try_into().unwrap());
        let has_control = word.wrapping_sub(ONES * 0x20) & !word & HIGH_BITS != 0;
        if has_byte(word, b'"') || has_byte(word, b'\\') || has_control {
            break;
        }
        offset += 8;
    }
    offset
        + bytes[offset..]
            .iter()
            .position(|&byte| ends_plain_run(byte))
            .unwrap_or(bytes.len() - offset)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn byte_at_a_time(bytes: &[u8]) -> usize {
        bytes
            .iter()
            .position(|&byte| ends_plain_run(byte))
            .unwrap_or(bytes.len())
    }

    #[test]
    fn every_scan_stops_where_a_byte_at_a_time_scan_does() {
        let mut text: Vec<u8> = (0u8..=255).cycle().take(4096).collect();
        text.retain(|&byte| !ends_plain_run(byte));
        for stop in [b'"', b'\\', 0x00, 0x1F] {
            for position in [0, 1, 7, 8, 15, 16, 17, 31, 40, 1000, text.len() - 1] {
                let mut sample = text.clone();
                sample[position] = stop;
                assert_eq!(
                    byte_at_a_time(&sample),
                    plain_string_run(&sample),
                    "byte {stop:#x} at {position}"
                );
                assert_eq!(
                    byte_at_a_time(&sample),
                    plain_string_run_swar(&sample),
                    "byte {stop:#x} at {position}"
                );
            }
        }
        assert_eq!(text.len(), plain_string_run(&text));
        assert_eq!(0, plain_string_run(&[]));
    }

    #[test]
    fn hex_digits_and_escapes() {
        assert_eq!(Some(10), hex_digit_value(b'a'));
        assert_eq!(Some(15), hex_digit_value(b'F'));
        assert_eq!(None, hex_digit_value(b'g'));
        assert_eq!(Some(b'\n'), escaped_byte(b'n'));
        assert_eq!(None, escaped_byte(b'u'));
        assert_eq!(None, escaped_byte(b'x'));
    }
}
