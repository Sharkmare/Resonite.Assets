//! Standard-alphabet RFC 4648 base64 that accepts and refuses exactly what .NET's base64 readers do.
const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
const PADDING: u8 = b'=';
const NOT_IN_ALPHABET: u8 = 0xff;
const SKIPPED: [u8; 4] = [b' ', b'\t', b'\r', b'\n'];

const DECODE_TABLE: [u8; 256] = {
    let mut table = [NOT_IN_ALPHABET; 256];
    let mut value = 0;
    while value < ALPHABET.len() {
        table[ALPHABET[value] as usize] = value as u8;
        value += 1;
    }
    table
};

pub(crate) fn encode(bytes: &[u8]) -> String {
    let mut text = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for group in bytes.chunks(3) {
        let joined = group
            .iter()
            .enumerate()
            .fold(0u32, |joined, (index, byte)| {
                joined | u32::from(*byte) << (16 - 8 * index)
            });
        for symbol in 0..4 {
            if symbol <= group.len() {
                text.push(char::from(
                    ALPHABET[(joined >> (18 - 6 * symbol) & 0x3f) as usize],
                ));
            } else {
                text.push(char::from(PADDING));
            }
        }
    }
    text
}

pub(crate) fn decode(text: &str) -> Result<Vec<u8>, String> {
    let symbols: Vec<u8> = text
        .bytes()
        .filter(|byte| !SKIPPED.contains(byte))
        .collect();
    if !symbols.len().is_multiple_of(4) {
        return Err(format!(
            "{} symbols is not a whole number of four-symbol groups",
            symbols.len()
        ));
    }
    let padding = symbols
        .iter()
        .rev()
        .take_while(|&&symbol| symbol == PADDING)
        .count();
    if padding > 2 {
        return Err(format!(
            "{padding} padding symbols, where at most 2 can end the text"
        ));
    }
    let mut bytes = Vec::with_capacity(symbols.len() / 4 * 3);
    let data_symbols = symbols.len() - padding;
    for (group_index, group) in symbols.chunks(4).enumerate() {
        let mut joined = 0u32;
        let mut used = 0;
        for (index, &symbol) in group.iter().enumerate() {
            let offset = group_index * 4 + index;
            if offset >= data_symbols {
                break;
            }
            let value = DECODE_TABLE[usize::from(symbol)];
            if value == NOT_IN_ALPHABET {
                return Err(format!(
                    "symbol {:?} at position {offset} is not in the base64 alphabet",
                    char::from(symbol)
                ));
            }
            joined |= u32::from(value) << (18 - 6 * index);
            used += 1;
        }
        let whole_bytes = used * 6 / 8;
        if joined & ((1 << (24 - 8 * whole_bytes)) - 1) != 0 {
            return Err("the last symbol carries bits past the last byte".to_owned());
        }
        bytes.extend((0..whole_bytes).map(|index| (joined >> (16 - 8 * index)) as u8));
    }
    Ok(bytes)
}

#[cfg(test)]
mod tests {
    use super::*;

    // RFC 4648 section 10.
    const RFC_VECTORS: [(&str, &str); 7] = [
        ("", ""),
        ("f", "Zg=="),
        ("fo", "Zm8="),
        ("foo", "Zm9v"),
        ("foob", "Zm9vYg=="),
        ("fooba", "Zm9vYmE="),
        ("foobar", "Zm9vYmFy"),
    ];

    #[test]
    fn rfc_4648_vectors_encode_and_decode() {
        for (plain, encoded) in RFC_VECTORS {
            assert_eq!(encoded, encode(plain.as_bytes()));
            assert_eq!(plain.as_bytes(), decode(encoded).unwrap());
        }
        let every_byte: Vec<u8> = (0..=255).collect();
        assert_eq!(every_byte, decode(&encode(&every_byte)).unwrap());
    }

    // Outcomes of .NET 11 Convert.FromBase64String and JsonElement.GetBytesFromBase64, which agree on all of them.
    #[test]
    fn accepts_and_refuses_what_dotnet_does() {
        let accepted: [(&str, &[u8]); 11] = [
            ("AA==", &[0]),
            ("AAA=", &[0, 0]),
            ("QQ==", b"A"),
            ("QUJD", b"ABC"),
            ("QU JD", b"ABC"),
            (" QUJD ", b"ABC"),
            ("QUJD\n", b"ABC"),
            ("QU\tJD", b"ABC"),
            ("QUJD\r\n", b"ABC"),
            ("Q Q = =", b"A"),
            ("QUI=", b"AB"),
        ];
        for (text, bytes) in accepted {
            assert_eq!(Ok(bytes.to_vec()), decode(text), "{text:?}");
        }
        let refused = [
            "QR==",
            "QQ",
            "QQ=",
            "Q===",
            "A===",
            "QQ==QQ==",
            "QQ=A",
            "====",
            "QUJ=",
            "-_8=",
            "QUJD\u{a0}",
            "QU\u{b}JD",
            "QU\u{c}JD",
        ];
        for text in refused {
            assert!(decode(text).is_err(), "{text:?}");
        }
    }
}
