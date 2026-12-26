//! A forward-only ustar, GNU and PAX tar reader, so a compressed stream is decompressed once.

use std::io::Read;

use crate::error::{invalid_data, Error, Result};

const BLOCK: usize = 512;
// The largest size whose padding to whole blocks still fits a signed 64-bit offset.
const MAX_SIZE: u64 = i64::MAX as u64 - (BLOCK as u64 - 1);

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum MemberKind {
    RegularFile,
    Directory,
    Other(&'static str),
}

pub struct TarReader<R: Read> {
    source: R,
    /// Bytes of the current member's data and padding that the caller left unread.
    remaining: u64,
    finished: bool,
    position: u64,
}

pub struct Member {
    pub name: String,
    pub kind: MemberKind,
    pub size: u64,
}

fn kind_of(flag: u8) -> MemberKind {
    match flag {
        b'0' | 0 => MemberKind::RegularFile,
        b'7' => MemberKind::Other("ContiguousFile"),
        b'5' => MemberKind::Directory,
        b'1' => MemberKind::Other("HardLink"),
        b'2' => MemberKind::Other("SymbolicLink"),
        b'3' => MemberKind::Other("CharacterDevice"),
        b'4' => MemberKind::Other("BlockDevice"),
        b'6' => MemberKind::Other("Fifo"),
        b'g' => MemberKind::Other("GlobalExtendedAttributes"),
        b'D' => MemberKind::Other("DirectoryList"),
        b'M' => MemberKind::Other("MultiVolume"),
        b'S' => MemberKind::Other("SparseFile"),
        b'V' => MemberKind::Other("TapeVolume"),
        _ => MemberKind::Other("unknown entry type"),
    }
}

fn padded(size: u64) -> u64 {
    size.div_ceil(BLOCK as u64) * BLOCK as u64
}

fn field_text(field: &[u8]) -> &[u8] {
    let end = field
        .iter()
        .position(|&byte| byte == 0)
        .unwrap_or(field.len());
    &field[..end]
}

fn shown(text: &[u8]) -> String {
    text.iter()
        .map(|&byte| match byte {
            0x20..=0x7E => char::from(byte).to_string(),
            _ => format!("\\x{byte:02x}"),
        })
        .collect()
}

fn octal(block: &[u8], start: usize, length: usize, what: &str, offset: u64) -> Result<u64> {
    let field = &block[start..start + length];
    let refuse = |problem: &str| {
        invalid_data(format!(
            "the tar header of '{}' at byte {offset} has a {what} field '{}' that {problem}",
            shown(field_text(&block[0..100])),
            shown(field_text(field))
        ))
    };
    if field.first().is_some_and(|&byte| byte & 0x80 != 0) {
        // Base-256, for a value too large for its octal field.
        if field[0] & 0x40 != 0 {
            return Err(refuse("is negative"));
        }
        let mut value: u64 = u64::from(field[0] & 0x3F);
        for &byte in &field[1..] {
            value = value
                .checked_mul(256)
                .and_then(|shifted| shifted.checked_add(u64::from(byte)))
                .ok_or_else(|| refuse("is too large"))?;
        }
        return Some(value)
            .filter(|&value| value <= MAX_SIZE)
            .ok_or_else(|| refuse("is too large"));
    }
    let text = field_text(field);
    let digits: Vec<u8> = text
        .iter()
        .copied()
        .skip_while(|&byte| byte == b' ')
        .take_while(|&byte| byte != b' ')
        .collect();
    if digits.is_empty() {
        return Ok(0);
    }
    let digits = std::str::from_utf8(&digits)
        .ok()
        .filter(|digits| digits.bytes().all(|byte| (b'0'..=b'7').contains(&byte)))
        .ok_or_else(|| refuse("is not an octal number"))?;
    u64::from_str_radix(digits, 8)
        .ok()
        .filter(|&value| value <= MAX_SIZE)
        .ok_or_else(|| refuse("is too large"))
}

fn utf8(bytes: &[u8], what: &str) -> Result<String> {
    String::from_utf8(bytes.to_vec())
        .map_err(|_| invalid_data(format!("the tar {what} is not UTF-8")))
}

/// Only ASCII digits: Rust's integer parse would also take a leading '+'.
fn decimal(digits: &[u8]) -> Option<u64> {
    if digits.is_empty() || !digits.iter().all(u8::is_ascii_digit) {
        return None;
    }
    std::str::from_utf8(digits).ok()?.parse().ok()
}

/// Other PAX records, such as macOS binary attributes, are skipped by their length prefix.
fn pax_records(records: &[u8], offset: u64) -> Result<(Option<String>, Option<u64>)> {
    let mut position = 0;
    let (mut path, mut size) = (None, None);
    while position < records.len() {
        let space = records[position..]
            .iter()
            .position(|&byte| byte == b' ')
            .ok_or_else(|| invalid_data("a PAX record has no length"))?;
        let length = decimal(&records[position..position + space])
            .and_then(|length| usize::try_from(length).ok())
            .filter(|&length| length > space + 1 && length <= records.len() - position)
            .ok_or_else(|| invalid_data("a PAX record's length is malformed"))?;
        let record = &records[position + space + 1..position + length];
        let record = record.strip_suffix(b"\n").unwrap_or(record);
        if let Some(value) = record.strip_prefix(b"path=") {
            path = Some(utf8(value, "PAX path")?);
        } else if let Some(value) = record.strip_prefix(b"size=") {
            size = Some(
                decimal(value)
                    .filter(|&value| value <= MAX_SIZE)
                    .ok_or_else(|| {
                        invalid_data(format!(
                            "the PAX header at byte {offset} has a size record '{}' that is not a decimal number",
                            shown(value)
                        ))
                    })?,
            );
        }
        position += length;
    }
    Ok((path, size))
}

impl<R: Read> TarReader<R> {
    /// What follows the end marker is read from here: a gzip source checks its trailer only at its end.
    pub fn source_mut(&mut self) -> &mut R {
        &mut self.source
    }

    pub fn new(source: R) -> Self {
        TarReader {
            source,
            remaining: 0,
            finished: false,
            position: 0,
        }
    }

    fn skip_remaining(&mut self) -> Result<()> {
        let skipped = std::io::copy(
            &mut (&mut self.source).take(self.remaining),
            &mut std::io::sink(),
        )?;
        if skipped != self.remaining {
            return Err(Error::EndOfStream);
        }
        self.position += skipped;
        self.remaining = 0;
        Ok(())
    }

    /// A short read, full or partial, ends the stream.
    fn read_block(&mut self) -> Result<Option<[u8; BLOCK]>> {
        let mut block = [0u8; BLOCK];
        let mut filled = 0;
        while filled < BLOCK {
            let read = self.source.read(&mut block[filled..])?;
            if read == 0 {
                if filled == 0 {
                    return Ok(None);
                }
                return Err(Error::EndOfStream);
            }
            filled += read;
        }
        self.position += BLOCK as u64;
        Ok(Some(block))
    }

    fn read_exact_data(&mut self, size: u64) -> Result<Vec<u8>> {
        let mut data = Vec::new();
        (&mut self.source).take(size).read_to_end(&mut data)?;
        if data.len() as u64 != size {
            return Err(Error::EndOfStream);
        }
        self.position += size;
        let padding = padded(size) - size;
        self.remaining = padding;
        self.skip_remaining()?;
        Ok(data)
    }

    pub fn next_member(&mut self) -> Result<Option<Member>> {
        if self.finished {
            return Ok(None);
        }
        self.skip_remaining()?;
        let mut long_name: Option<String> = None;
        let mut pax_size: Option<u64> = None;
        loop {
            let offset = self.position;
            let Some(block) = self.read_block()? else {
                self.finished = true;
                return Ok(None);
            };
            if block.iter().all(|&byte| byte == 0) {
                self.finished = true;
                return Ok(None);
            }
            let stored = octal(&block, 148, 8, "checksum", offset)?;
            let unsigned: u64 = block
                .iter()
                .enumerate()
                .map(|(index, &byte)| {
                    if (148..156).contains(&index) {
                        u64::from(b' ')
                    } else {
                        u64::from(byte)
                    }
                })
                .sum();
            let signed: i64 = block
                .iter()
                .enumerate()
                .map(|(index, &byte)| {
                    if (148..156).contains(&index) {
                        i64::from(b' ')
                    } else {
                        i64::from(byte as i8)
                    }
                })
                .sum();
            if stored != unsigned && stored as i64 != signed {
                return Err(invalid_data(
                    "a tar header's checksum does not match its bytes",
                ));
            }
            let size = octal(&block, 124, 12, "size", offset)?;
            let flag = block[156];
            match flag {
                b'L' => {
                    let data = self.read_exact_data(size)?;
                    long_name = Some(utf8(field_text(&data), "long name")?);
                    continue;
                }
                b'K' => {
                    self.read_exact_data(size)?;
                    continue;
                }
                b'x' => {
                    let data = self.read_exact_data(size)?;
                    let (path, record_size) = pax_records(&data, offset)?;
                    long_name = path.or(long_name);
                    pax_size = record_size.or(pax_size);
                    continue;
                }
                _ => {}
            }
            let name = match long_name.take() {
                Some(name) => name,
                None => {
                    let name = utf8(field_text(&block[0..100]), "member name")?;
                    // GNU uses the ustar prefix bytes for other fields.
                    let is_posix = &block[257..263] == b"ustar\0";
                    let prefix = if is_posix {
                        field_text(&block[345..500])
                    } else {
                        &[]
                    };
                    if prefix.is_empty() {
                        name
                    } else {
                        format!("{}/{name}", utf8(prefix, "member name prefix")?)
                    }
                }
            };
            let kind = kind_of(flag);
            // A directory's size is not data that follows it.
            let data_size = if kind == MemberKind::Directory {
                0
            } else {
                pax_size.unwrap_or(size)
            };
            self.remaining = padded(data_size);
            return Ok(Some(Member {
                name,
                kind,
                size: data_size,
            }));
        }
    }

    /// The caller reads at most `size` bytes and the rest is skipped at the next member.
    pub fn data(&mut self, member: &Member) -> MemberData<'_, R> {
        MemberData {
            reader: self,
            left: member.size,
        }
    }
}

pub struct MemberData<'r, R: Read> {
    reader: &'r mut TarReader<R>,
    left: u64,
}

impl<R: Read> Read for MemberData<'_, R> {
    fn read(&mut self, buffer: &mut [u8]) -> std::io::Result<usize> {
        if self.left == 0 {
            return Ok(0);
        }
        let wanted = buffer
            .len()
            .min(usize::try_from(self.left).unwrap_or(usize::MAX));
        let read = self.reader.source.read(&mut buffer[..wanted])?;
        if read == 0 {
            return Err(std::io::Error::new(
                std::io::ErrorKind::UnexpectedEof,
                "the archive ends inside a member",
            ));
        }
        self.left -= read as u64;
        self.reader.remaining -= read as u64;
        self.reader.position += read as u64;
        Ok(read)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn header(name: &str, size: usize, flag: u8, prefix: &str, magic: &[u8; 8]) -> [u8; BLOCK] {
        let mut block = [0u8; BLOCK];
        block[..name.len()].copy_from_slice(name.as_bytes());
        block[100..108].copy_from_slice(b"0000644\0");
        block[124..136].copy_from_slice(format!("{size:011o}\0").as_bytes());
        block[156] = flag;
        block[257..265].copy_from_slice(magic);
        block[345..345 + prefix.len()].copy_from_slice(prefix.as_bytes());
        block[148..156].copy_from_slice(b"        ");
        let checksum: u32 = block.iter().map(|&byte| u32::from(byte)).sum();
        block[148..156].copy_from_slice(format!("{checksum:06o}\0 ").as_bytes());
        block
    }

    fn member(
        archive: &mut Vec<u8>,
        name: &str,
        data: &[u8],
        flag: u8,
        prefix: &str,
        magic: &[u8; 8],
    ) {
        archive.extend_from_slice(&header(name, data.len(), flag, prefix, magic));
        archive.extend_from_slice(data);
        archive.resize(archive.len().div_ceil(BLOCK) * BLOCK, 0);
    }

    const POSIX: &[u8; 8] = b"ustar\x0000";
    const GNU: &[u8; 8] = b"ustar  \0";

    fn names(archive: &[u8]) -> Result<Vec<(String, Vec<u8>)>> {
        let mut reader = TarReader::new(archive);
        let mut found = Vec::new();
        while let Some(member) = reader.next_member()? {
            let mut data = Vec::new();
            reader.data(&member).read_to_end(&mut data)?;
            found.push((member.name, data));
        }
        Ok(found)
    }

    #[test]
    fn a_gnu_long_name_names_the_next_member() {
        let long = format!("{}/asset", "a".repeat(120));
        let mut archive = Vec::new();
        member(
            &mut archive,
            "././@LongLink",
            format!("{long}\0").as_bytes(),
            b'L',
            "",
            GNU,
        );
        member(&mut archive, "truncated", b"body", b'0', "", GNU);
        archive.extend_from_slice(&[0u8; BLOCK * 2]);
        assert_eq!(names(&archive).unwrap(), vec![(long, b"body".to_vec())]);
    }

    #[test]
    fn a_posix_prefix_is_joined_to_the_name_and_a_gnu_one_is_not() {
        let mut archive = Vec::new();
        member(&mut archive, "asset", b"x", b'0', "folder", POSIX);
        member(&mut archive, "meta", b"y", b'0', "", GNU);
        assert_eq!(
            names(&archive).unwrap(),
            vec![
                ("folder/asset".to_owned(), b"x".to_vec()),
                ("meta".to_owned(), b"y".to_vec())
            ]
        );
    }

    #[test]
    fn a_pax_path_record_names_the_member() {
        let mut archive = Vec::new();
        member(
            &mut archive,
            "PaxHeader",
            b"22 path=0f/asset.meta\n6 a=b\n",
            b'x',
            "",
            POSIX,
        );
        member(&mut archive, "placeholder", b"z", b'0', "", POSIX);
        assert_eq!(
            names(&archive).unwrap(),
            vec![("0f/asset.meta".to_owned(), b"z".to_vec())]
        );
    }

    #[test]
    fn a_pax_size_record_sizes_the_member_and_a_binary_record_is_skipped_by_its_length() {
        // A macOS extended attribute: binary, a newline inside, delimited only by its length.
        let records: &[u8] = b"24 SCHILY.xattr.a=\x80\xff\n\x00\n\n9 size=3\n";
        let mut archive = Vec::new();
        member(&mut archive, "PaxHeader", records, b'x', "", POSIX);
        archive.extend_from_slice(&header("sized", 0, b'0', "", POSIX));
        archive.extend_from_slice(b"abc");
        archive.resize(archive.len().div_ceil(BLOCK) * BLOCK, 0);
        assert_eq!(
            names(&archive).unwrap(),
            vec![("sized".to_owned(), b"abc".to_vec())]
        );
        assert!(pax_records(b"+9 size=3\n", 0).is_err());
        assert!(pax_records(b"10 size=-3\n", 0).is_err());
    }

    #[test]
    fn a_wrong_checksum_and_a_cut_member_are_refused() {
        let mut archive = Vec::new();
        member(&mut archive, "asset", b"data", b'0', "", POSIX);
        let mut damaged = archive.clone();
        damaged[0] = b'b';
        assert!(matches!(names(&damaged), Err(Error::InvalidData(_))));
        let cut = &archive[..BLOCK + 2];
        assert!(names(cut).is_err());
        let half_header = &archive[..100];
        assert!(matches!(names(half_header), Err(Error::EndOfStream)));
    }

    #[test]
    fn a_directory_and_a_link_are_told_apart_from_a_file() {
        let mut archive = Vec::new();
        member(&mut archive, "folder/", b"", b'5', "", POSIX);
        member(&mut archive, "link", b"", b'2', "", POSIX);
        let mut reader = TarReader::new(&archive[..]);
        assert_eq!(
            reader.next_member().unwrap().unwrap().kind,
            MemberKind::Directory
        );
        assert_eq!(
            reader.next_member().unwrap().unwrap().kind,
            MemberKind::Other("SymbolicLink")
        );
        assert!(reader.next_member().unwrap().is_none());
    }
}
