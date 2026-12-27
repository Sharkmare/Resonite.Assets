//! The ZIP subset packages use, written byte for byte as the zip crate 2.4.2 wrote it.
use crate::binary::u32_at;
use crate::compression::stated_capacity;
use std::collections::{HashMap, HashSet};
use std::io::{Read, Seek, SeekFrom, Write};

use flate2::read::DeflateDecoder;
use flate2::write::DeflateEncoder;
use flate2::{Compression, Crc};

use crate::error::{invalid_data, invalid_operation, not_supported, Result};

const LOCAL_HEADER_SIGNATURE: u32 = 0x0403_4b50;
const CENTRAL_HEADER_SIGNATURE: u32 = 0x0201_4b50;
const END_SIGNATURE: u32 = 0x0605_4b50;
const ZIP64_END_SIGNATURE: u32 = 0x0606_4b50;
const ZIP64_LOCATOR_SIGNATURE: u32 = 0x0706_4b50;

const LOCAL_HEADER_BYTES: usize = 30;
const CENTRAL_HEADER_BYTES: usize = 46;
const END_BYTES: usize = 22;
const ZIP64_END_BYTES: usize = 56;
const ZIP64_LOCATOR_BYTES: usize = 20;
const MAX_COMMENT_BYTES: usize = u16::MAX as usize;

const ZIP64_EXTRA_TAG: u16 = 0x0001;
const UNICODE_PATH_EXTRA_TAG: u16 = 0x7075;
// A 32-bit field at this value defers to the ZIP64 extra field.
const ZIP64_THRESHOLD: u64 = u32::MAX as u64;
const ZIP64_ENTRY_THRESHOLD: u64 = u16::MAX as u64;

const FLAG_ENCRYPTED: u16 = 1;
const FLAG_UTF8_NAME: u16 = 1 << 11;

const VERSION_BASE: u16 = 10;
const VERSION_DEFLATE: u16 = 20;
const VERSION_ZIP64: u16 = 45;
const MADE_BY_UNIX: u16 = 3 << 8;
// A regular file, rw-r--r--, in the high half as Unix hosts record it.
const UNIX_FILE_ATTRIBUTES: u32 = 0o100644 << 16;
// MS-DOS date of 1980-01-01, the earliest it can hold, with midnight as the time part.
const DOS_DATE_1980: u16 = 0x0021;
const DOS_TIME_MIDNIGHT: u16 = 0;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Method {
    Stored,
    Deflated,
}

impl Method {
    fn code(self) -> u16 {
        match self {
            Method::Stored => 0,
            Method::Deflated => 8,
        }
    }
}

struct Entry {
    name: String,
    flags: u16,
    method: u16,
    crc: u32,
    compressed_size: u64,
    uncompressed_size: u64,
    header_offset: u64,
}

pub(crate) struct ZipReader<R> {
    reader: R,
    archive_length: u64,
    entries: Vec<Entry>,
}

impl<R: Read + Seek> ZipReader<R> {
    pub(crate) fn new(mut reader: R) -> Result<Self> {
        let archive_length = reader.seek(SeekFrom::End(0))?;
        let directory = find_central_directory(&mut reader, archive_length)?;
        reader.seek(SeekFrom::Start(directory.offset))?;
        let mut central = vec![0u8; directory.size as usize];
        reader.read_exact(&mut central)?;
        let entries = parse_central_directory(&central, &directory, archive_length)?;
        Ok(Self {
            reader,
            archive_length,
            entries,
        })
    }

    pub(crate) fn len(&self) -> usize {
        self.entries.len()
    }

    pub(crate) fn name(&self, index: usize) -> &str {
        &self.entries[index].name
    }

    pub(crate) fn read(&mut self, index: usize) -> Result<Vec<u8>> {
        let entry = &self.entries[index];
        let name = &entry.name;
        if entry.flags & FLAG_ENCRYPTED != 0 {
            return Err(not_supported(format!("Entry {name} is encrypted.")));
        }
        let method = match entry.method {
            0 => Method::Stored,
            8 => Method::Deflated,
            other => {
                return Err(not_supported(format!(
                "Entry {name} uses compression method {other}; only stored and deflated are read."
            )))
            }
        };
        let header_end = entry.header_offset + LOCAL_HEADER_BYTES as u64;
        if header_end > self.archive_length {
            return Err(invalid_data(format!(
                "Entry {name} has its local header past the end of the archive."
            )));
        }
        self.reader.seek(SeekFrom::Start(entry.header_offset))?;
        let mut header = [0u8; LOCAL_HEADER_BYTES];
        self.reader.read_exact(&mut header)?;
        if u32_at(&header, 0) != LOCAL_HEADER_SIGNATURE {
            return Err(invalid_data(format!(
                "Entry {name} has no local header where the central directory points."
            )));
        }
        // The local name and extra field may differ in length from the central copies.
        let data_start =
            header_end + u64::from(u16_at(&header, 26)) + u64::from(u16_at(&header, 28));
        let data_end = data_start.checked_add(entry.compressed_size);
        if data_end.is_none_or(|end| end > self.archive_length) {
            return Err(invalid_data(format!(
                "Entry {name} runs past the end of the archive."
            )));
        }
        self.reader.seek(SeekFrom::Start(data_start))?;
        let stored = (&mut self.reader).take(entry.compressed_size);
        let mut bytes = Vec::with_capacity(stated_capacity(
            entry.uncompressed_size,
            entry.compressed_size as usize,
        ));
        let limit = entry.uncompressed_size.saturating_add(1);
        match method {
            Method::Stored => stored.take(limit).read_to_end(&mut bytes),
            Method::Deflated => DeflateDecoder::new(stored)
                .take(limit)
                .read_to_end(&mut bytes),
        }
        .map_err(|error| invalid_data(format!("Entry {name} cannot be decompressed: {error}.")))?;
        if bytes.len() as u64 != entry.uncompressed_size {
            return Err(invalid_data(format!(
                "Entry {name} does not hold the {} bytes the central directory says.",
                entry.uncompressed_size
            )));
        }
        let mut crc = Crc::new();
        crc.update(&bytes);
        if crc.sum() != entry.crc {
            return Err(invalid_data(format!(
                "Entry {name} fails its CRC-32 check."
            )));
        }
        Ok(bytes)
    }
}

struct CentralDirectory {
    offset: u64,
    size: u64,
    entry_count: u64,
    // Bytes in front of the archive, as a self-extractor carries, that shift every recorded offset.
    archive_offset: u64,
}

fn find_central_directory<R: Read + Seek>(
    reader: &mut R,
    archive_length: u64,
) -> Result<CentralDirectory> {
    let tail_length = archive_length.min((END_BYTES + MAX_COMMENT_BYTES) as u64);
    if tail_length < END_BYTES as u64 {
        return Err(invalid_data(
            "The archive is too short to hold a ZIP end of central directory.",
        ));
    }
    let tail_start = archive_length - tail_length;
    reader.seek(SeekFrom::Start(tail_start))?;
    let mut tail = vec![0u8; tail_length as usize];
    reader.read_exact(&mut tail)?;
    let end_in_tail = (0..=tail.len() - END_BYTES)
        .rev()
        .find(|&position| {
            u32_at(&tail, position) == END_SIGNATURE
                && position + END_BYTES + usize::from(u16_at(&tail, position + 20)) <= tail.len()
        })
        .ok_or_else(|| invalid_data("The archive has no ZIP end of central directory."))?;
    let end_position = tail_start + end_in_tail as u64;
    let end = &tail[end_in_tail..end_in_tail + END_BYTES];

    let mut entry_count = u64::from(u16_at(end, 10));
    let mut size = u64::from(u32_at(end, 12));
    let mut offset = u64::from(u32_at(end, 16));
    let mut directory_end = end_position;
    if let Some(zip64_end_position) = zip64_end_position(reader, end_position)? {
        reader.seek(SeekFrom::Start(zip64_end_position))?;
        let mut zip64_end = [0u8; ZIP64_END_BYTES];
        reader.read_exact(&mut zip64_end)?;
        if u32_at(&zip64_end, 0) != ZIP64_END_SIGNATURE {
            return Err(invalid_data(
                "The ZIP64 locator points at no ZIP64 end of central directory.",
            ));
        }
        entry_count = u64_at(&zip64_end, 32);
        size = u64_at(&zip64_end, 40);
        offset = u64_at(&zip64_end, 48);
        directory_end = zip64_end_position;
    }
    let recorded_end = offset
        .checked_add(size)
        .filter(|recorded_end| *recorded_end <= directory_end)
        .ok_or_else(|| invalid_data("The central directory runs past the end of the archive."))?;
    let archive_offset = directory_end - recorded_end;
    Ok(CentralDirectory {
        offset: offset + archive_offset,
        size,
        entry_count,
        archive_offset,
    })
}

fn zip64_end_position<R: Read + Seek>(reader: &mut R, end_position: u64) -> Result<Option<u64>> {
    let Some(locator_position) = end_position.checked_sub(ZIP64_LOCATOR_BYTES as u64) else {
        return Ok(None);
    };
    reader.seek(SeekFrom::Start(locator_position))?;
    let mut locator = [0u8; ZIP64_LOCATOR_BYTES];
    reader.read_exact(&mut locator)?;
    if u32_at(&locator, 0) != ZIP64_LOCATOR_SIGNATURE {
        return Ok(None);
    }
    let position = u64_at(&locator, 8);
    let end = position.checked_add(ZIP64_END_BYTES as u64);
    if end.is_none_or(|end| end > locator_position) {
        return Err(invalid_data(
            "The ZIP64 locator points past the end of the archive.",
        ));
    }
    Ok(Some(position))
}

fn parse_central_directory(
    central: &[u8],
    directory: &CentralDirectory,
    archive_length: u64,
) -> Result<Vec<Entry>> {
    let mut entries: Vec<Entry> = Vec::new();
    // A repeated name keeps its first place and its last data, as the zip crate did.
    let mut positions: HashMap<String, usize> = HashMap::new();
    let mut cursor = 0usize;
    for number in 0..directory.entry_count {
        let truncated = || {
            invalid_data(format!(
                "The central directory is truncated at entry {} of {}.",
                number + 1,
                directory.entry_count
            ))
        };
        let header = central
            .get(cursor..cursor + CENTRAL_HEADER_BYTES)
            .ok_or_else(truncated)?;
        if u32_at(header, 0) != CENTRAL_HEADER_SIGNATURE {
            return Err(truncated());
        }
        let name_length = usize::from(u16_at(header, 28));
        let extra_length = usize::from(u16_at(header, 30));
        let comment_length = usize::from(u16_at(header, 32));
        let variable_start = cursor + CENTRAL_HEADER_BYTES;
        let variable_end = variable_start + name_length + extra_length + comment_length;
        let variable = central
            .get(variable_start..variable_end)
            .ok_or_else(truncated)?;
        let raw_name = &variable[..name_length];
        let extra = &variable[name_length..name_length + extra_length];
        let flags = u16_at(header, 8);
        let mut entry = Entry {
            name: decode_name(raw_name, flags),
            flags,
            method: u16_at(header, 10),
            crc: u32_at(header, 16),
            compressed_size: u64::from(u32_at(header, 20)),
            uncompressed_size: u64::from(u32_at(header, 24)),
            header_offset: u64::from(u32_at(header, 42)),
        };
        apply_extra_fields(&mut entry, raw_name, extra)?;
        entry.header_offset = entry.header_offset.saturating_add(directory.archive_offset);
        if entry.header_offset >= archive_length {
            return Err(invalid_data(format!(
                "Entry {} has its local header past the end of the archive.",
                entry.name
            )));
        }
        match positions.get(&entry.name) {
            Some(&position) => entries[position] = entry,
            None => {
                positions.insert(entry.name.clone(), entries.len());
                entries.push(entry);
            }
        }
        cursor = variable_end;
    }
    Ok(entries)
}

fn apply_extra_fields(entry: &mut Entry, raw_name: &[u8], extra: &[u8]) -> Result<()> {
    let mut cursor = 0usize;
    while cursor + 4 <= extra.len() {
        let tag = u16_at(extra, cursor);
        let length = usize::from(u16_at(extra, cursor + 2));
        let body = extra.get(cursor + 4..cursor + 4 + length).ok_or_else(|| {
            invalid_data(format!("Entry {} has a truncated extra field.", entry.name))
        })?;
        match tag {
            ZIP64_EXTRA_TAG => apply_zip64_field(entry, body)?,
            UNICODE_PATH_EXTRA_TAG => {
                if let Some(name) = unicode_path(raw_name, body) {
                    entry.name = name;
                }
            }
            _ => {}
        }
        cursor += 4 + length;
    }
    Ok(())
}

// Only the fields whose 32-bit copy is saturated are present, in this order.
fn apply_zip64_field(entry: &mut Entry, body: &[u8]) -> Result<()> {
    let mut values = body
        .as_chunks::<8>()
        .0
        .iter()
        .map(|chunk| u64::from_le_bytes(*chunk));
    let mut next = |field: &mut u64| -> Result<()> {
        if *field == ZIP64_THRESHOLD {
            *field = values.next().ok_or_else(|| {
                invalid_data(format!(
                    "Entry {} has a ZIP64 field too short for its sizes.",
                    entry.name
                ))
            })?;
        }
        Ok(())
    };
    let mut uncompressed = entry.uncompressed_size;
    let mut compressed = entry.compressed_size;
    let mut offset = entry.header_offset;
    next(&mut uncompressed)?;
    next(&mut compressed)?;
    next(&mut offset)?;
    entry.uncompressed_size = uncompressed;
    entry.compressed_size = compressed;
    entry.header_offset = offset;
    Ok(())
}

// Info-ZIP Unicode Path, ignored when its CRC-32 no longer matches the header's own name.
fn unicode_path(raw_name: &[u8], body: &[u8]) -> Option<String> {
    if body.len() < 5 || body[0] != 1 {
        return None;
    }
    let mut crc = Crc::new();
    crc.update(raw_name);
    if crc.sum() != u32_at(body, 1) {
        return None;
    }
    String::from_utf8(body[5..].to_vec()).ok()
}

fn decode_name(raw_name: &[u8], flags: u16) -> String {
    if flags & FLAG_UTF8_NAME != 0 {
        return String::from_utf8_lossy(raw_name).into_owned();
    }
    raw_name
        .iter()
        .map(|&byte| match byte {
            0x00..=0x7f => char::from(byte),
            high => char::from_u32(u32::from(CP437_HIGH[usize::from(high - 0x80)]))
                .unwrap_or(char::REPLACEMENT_CHARACTER),
        })
        .collect()
}

// IBM code page 437, bytes 0x80 to 0xFF: the name encoding an entry without the UTF-8 flag is read in.
const CP437_HIGH: [u16; 128] = [
    0x00c7, 0x00fc, 0x00e9, 0x00e2, 0x00e4, 0x00e0, 0x00e5, 0x00e7, 0x00ea, 0x00eb, 0x00e8, 0x00ef,
    0x00ee, 0x00ec, 0x00c4, 0x00c5, 0x00c9, 0x00e6, 0x00c6, 0x00f4, 0x00f6, 0x00f2, 0x00fb, 0x00f9,
    0x00ff, 0x00d6, 0x00dc, 0x00a2, 0x00a3, 0x00a5, 0x20a7, 0x0192, 0x00e1, 0x00ed, 0x00f3, 0x00fa,
    0x00f1, 0x00d1, 0x00aa, 0x00ba, 0x00bf, 0x2310, 0x00ac, 0x00bd, 0x00bc, 0x00a1, 0x00ab, 0x00bb,
    0x2591, 0x2592, 0x2593, 0x2502, 0x2524, 0x2561, 0x2562, 0x2556, 0x2555, 0x2563, 0x2551, 0x2557,
    0x255d, 0x255c, 0x255b, 0x2510, 0x2514, 0x2534, 0x252c, 0x251c, 0x2500, 0x253c, 0x255e, 0x255f,
    0x255a, 0x2554, 0x2569, 0x2566, 0x2560, 0x2550, 0x256c, 0x2567, 0x2568, 0x2564, 0x2565, 0x2559,
    0x2558, 0x2552, 0x2553, 0x256b, 0x256a, 0x2518, 0x250c, 0x2588, 0x2584, 0x258c, 0x2590, 0x2580,
    0x03b1, 0x00df, 0x0393, 0x03c0, 0x03a3, 0x03c3, 0x00b5, 0x03c4, 0x03a6, 0x0398, 0x03a9, 0x03b4,
    0x221e, 0x03c6, 0x03b5, 0x2229, 0x2261, 0x00b1, 0x2265, 0x2264, 0x2320, 0x2321, 0x00f7, 0x2248,
    0x00b0, 0x2219, 0x00b7, 0x221a, 0x207f, 0x00b2, 0x25a0, 0x00a0,
];

pub(crate) struct ZipWriter<W: Write + Seek> {
    // A writer dropped before finishing still writes its central directory, as the zip crate's did.
    output: Option<W>,
    position: Option<u64>,
    central_directory: Vec<u8>,
    entry_count: u64,
    version_needed: u16,
    names: HashSet<String>,
}

impl<W: Write + Seek> ZipWriter<W> {
    pub(crate) fn new(output: W) -> Self {
        Self {
            output: Some(output),
            position: None,
            central_directory: Vec::new(),
            entry_count: 0,
            version_needed: VERSION_BASE,
            names: HashSet::new(),
        }
    }

    pub(crate) fn write_entry(&mut self, name: &str, bytes: &[u8], method: Method) -> Result<()> {
        let compressed = compress(bytes, method)?;
        let compressed_size = compressed.as_ref().map_or(bytes.len(), Vec::len) as u64;
        let zip64 = bytes.len() as u64 >= ZIP64_THRESHOLD || compressed_size >= ZIP64_THRESHOLD;
        self.write_prepared(
            name,
            bytes,
            compressed.as_deref().unwrap_or(bytes),
            method,
            zip64,
        )
    }

    fn write_prepared(
        &mut self,
        name: &str,
        bytes: &[u8],
        data: &[u8],
        method: Method,
        zip64: bool,
    ) -> Result<()> {
        if !self.names.insert(name.to_owned()) {
            return Err(invalid_operation(format!(
                "The archive already has an entry {name}."
            )));
        }
        let header_offset = self.position()?;
        let mut crc = Crc::new();
        crc.update(bytes);
        let header = EntryHeader {
            name,
            method,
            crc: crc.sum(),
            compressed_size: data.len() as u64,
            uncompressed_size: bytes.len() as u64,
            header_offset,
            zip64,
        };
        let local = header.local();
        let output = self
            .output
            .as_mut()
            .expect("the writer is open until finished");
        output.write_all(&local)?;
        output.write_all(data)?;
        self.position = Some(header_offset + local.len() as u64 + data.len() as u64);
        self.central_directory.extend_from_slice(&header.central());
        self.entry_count += 1;
        self.version_needed = self.version_needed.max(header.version_needed());
        Ok(())
    }

    pub(crate) fn finish(mut self) -> Result<W> {
        self.write_end()?;
        Ok(self
            .output
            .take()
            .expect("the writer is open until finished"))
    }

    fn position(&mut self) -> Result<u64> {
        if let Some(position) = self.position {
            return Ok(position);
        }
        let output = self
            .output
            .as_mut()
            .expect("the writer is open until finished");
        let position = output.stream_position()?;
        self.position = Some(position);
        Ok(position)
    }

    fn write_end(&mut self) -> Result<()> {
        let central_start = self.position()?;
        let central_size = self.central_directory.len() as u64;
        let mut end = Vec::new();
        let needs_zip64 = self.entry_count > ZIP64_ENTRY_THRESHOLD
            || central_size.max(central_start) > ZIP64_THRESHOLD;
        if needs_zip64 {
            put_u32(&mut end, ZIP64_END_SIGNATURE);
            put_u64(&mut end, (ZIP64_END_BYTES - 12) as u64);
            put_u16(&mut end, self.version_needed);
            put_u16(&mut end, self.version_needed);
            put_u32(&mut end, 0);
            put_u32(&mut end, 0);
            put_u64(&mut end, self.entry_count);
            put_u64(&mut end, self.entry_count);
            put_u64(&mut end, central_size);
            put_u64(&mut end, central_start);
            put_u32(&mut end, ZIP64_LOCATOR_SIGNATURE);
            put_u32(&mut end, 0);
            put_u64(&mut end, central_start + central_size);
            put_u32(&mut end, 1);
        }
        let short_count = self.entry_count.min(ZIP64_ENTRY_THRESHOLD) as u16;
        put_u32(&mut end, END_SIGNATURE);
        put_u16(&mut end, 0);
        put_u16(&mut end, 0);
        put_u16(&mut end, short_count);
        put_u16(&mut end, short_count);
        put_u32(&mut end, central_size.min(ZIP64_THRESHOLD) as u32);
        put_u32(&mut end, central_start.min(ZIP64_THRESHOLD) as u32);
        put_u16(&mut end, 0);
        let output = self
            .output
            .as_mut()
            .expect("the writer is open until finished");
        output.write_all(&self.central_directory)?;
        output.write_all(&end)?;
        Ok(())
    }
}

impl<W: Write + Seek> Drop for ZipWriter<W> {
    fn drop(&mut self) {
        if self.output.is_some() {
            let _ = self.write_end();
        }
    }
}

// Deflate at level 6, the zip crate's default, with stored data written as it is.
fn compress(bytes: &[u8], method: Method) -> Result<Option<Vec<u8>>> {
    match method {
        Method::Stored => Ok(None),
        Method::Deflated => {
            let mut encoder = DeflateEncoder::new(Vec::new(), Compression::default());
            encoder.write_all(bytes)?;
            Ok(Some(encoder.finish()?))
        }
    }
}

struct EntryHeader<'a> {
    name: &'a str,
    method: Method,
    crc: u32,
    compressed_size: u64,
    uncompressed_size: u64,
    header_offset: u64,
    zip64: bool,
}

impl EntryHeader<'_> {
    fn version_needed(&self) -> u16 {
        let method_version = match self.method {
            Method::Stored => VERSION_BASE,
            Method::Deflated => VERSION_DEFLATE,
        };
        let feature_version = if self.zip64 {
            VERSION_ZIP64
        } else {
            VERSION_BASE
        };
        method_version.max(feature_version)
    }

    fn flags(&self) -> u16 {
        if self.name.is_ascii() {
            0
        } else {
            FLAG_UTF8_NAME
        }
    }

    // Past 4 GiB, zip 2.4.2 put the offset here even for an entry that is not ZIP64.
    fn extra(&self) -> Vec<u8> {
        let mut values = Vec::new();
        if self.zip64 {
            put_u64(&mut values, self.uncompressed_size);
            put_u64(&mut values, self.compressed_size);
        }
        if self.header_offset >= ZIP64_THRESHOLD {
            put_u64(&mut values, self.header_offset);
        }
        if values.is_empty() {
            return values;
        }
        let mut extra = Vec::with_capacity(4 + values.len());
        put_u16(&mut extra, ZIP64_EXTRA_TAG);
        put_u16(&mut extra, values.len() as u16);
        extra.extend_from_slice(&values);
        extra
    }

    fn size_field(&self, size: u64) -> u32 {
        if self.zip64 {
            ZIP64_THRESHOLD as u32
        } else {
            size as u32
        }
    }

    fn local(&self) -> Vec<u8> {
        let extra = self.extra();
        let mut header = Vec::with_capacity(LOCAL_HEADER_BYTES + self.name.len() + extra.len());
        put_u32(&mut header, LOCAL_HEADER_SIGNATURE);
        put_u16(&mut header, self.version_needed());
        put_u16(&mut header, self.flags());
        put_u16(&mut header, self.method.code());
        put_u16(&mut header, DOS_TIME_MIDNIGHT);
        put_u16(&mut header, DOS_DATE_1980);
        put_u32(&mut header, self.crc);
        put_u32(&mut header, self.size_field(self.compressed_size));
        put_u32(&mut header, self.size_field(self.uncompressed_size));
        put_u16(&mut header, self.name.len() as u16);
        put_u16(&mut header, extra.len() as u16);
        header.extend_from_slice(self.name.as_bytes());
        header.extend_from_slice(&extra);
        header
    }

    fn central(&self) -> Vec<u8> {
        let extra = self.extra();
        let mut header = Vec::with_capacity(CENTRAL_HEADER_BYTES + self.name.len() + extra.len());
        put_u32(&mut header, CENTRAL_HEADER_SIGNATURE);
        put_u16(&mut header, MADE_BY_UNIX | self.version_needed());
        put_u16(&mut header, self.version_needed());
        put_u16(&mut header, self.flags());
        put_u16(&mut header, self.method.code());
        put_u16(&mut header, DOS_TIME_MIDNIGHT);
        put_u16(&mut header, DOS_DATE_1980);
        put_u32(&mut header, self.crc);
        put_u32(&mut header, self.size_field(self.compressed_size));
        put_u32(&mut header, self.size_field(self.uncompressed_size));
        put_u16(&mut header, self.name.len() as u16);
        put_u16(&mut header, extra.len() as u16);
        put_u16(&mut header, 0);
        put_u16(&mut header, 0);
        put_u16(&mut header, 0);
        put_u32(&mut header, UNIX_FILE_ATTRIBUTES);
        put_u32(&mut header, self.header_offset.min(ZIP64_THRESHOLD) as u32);
        header.extend_from_slice(self.name.as_bytes());
        header.extend_from_slice(&extra);
        header
    }
}

fn u16_at(bytes: &[u8], offset: usize) -> u16 {
    u16::from_le_bytes([bytes[offset], bytes[offset + 1]])
}

fn u64_at(bytes: &[u8], offset: usize) -> u64 {
    u64::from_le_bytes(bytes[offset..offset + 8].try_into().unwrap())
}

fn put_u16(out: &mut Vec<u8>, value: u16) {
    out.extend_from_slice(&value.to_le_bytes());
}

fn put_u32(out: &mut Vec<u8>, value: u32) {
    out.extend_from_slice(&value.to_le_bytes());
}

fn put_u64(out: &mut Vec<u8>, value: u64) {
    out.extend_from_slice(&value.to_le_bytes());
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::Error;
    use crate::packages::signature;
    use std::io::Cursor;

    const FIVE_GIB: u64 = 5 << 30;
    const UNICODE_NAME: &str = "Variants/abc/\u{fc}n\u{ef}code";

    // A stream whose positions start at a base offset, so an archive can sit past 4 GiB without the bytes.
    struct OffsetStream {
        base: u64,
        bytes: Vec<u8>,
        cursor: u64,
    }

    impl OffsetStream {
        fn at(base: u64) -> Self {
            Self {
                base,
                bytes: Vec::new(),
                cursor: base,
            }
        }
    }

    impl Write for OffsetStream {
        fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
            let start = (self.cursor - self.base) as usize;
            if self.bytes.len() < start + buf.len() {
                self.bytes.resize(start + buf.len(), 0);
            }
            self.bytes[start..start + buf.len()].copy_from_slice(buf);
            self.cursor += buf.len() as u64;
            Ok(buf.len())
        }

        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }

    impl Read for OffsetStream {
        // Below the base the stream holds zeros, as a 5 GiB file whose archive starts there would.
        fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
            if self.cursor < self.base {
                let zeros = buf.len().min((self.base - self.cursor) as usize);
                buf[..zeros].fill(0);
                self.cursor += zeros as u64;
                return Ok(zeros);
            }
            let start = (self.cursor - self.base) as usize;
            let available = self.bytes.len().saturating_sub(start).min(buf.len());
            buf[..available].copy_from_slice(&self.bytes[start..start + available]);
            self.cursor += available as u64;
            Ok(available)
        }
    }

    impl Seek for OffsetStream {
        fn seek(&mut self, position: SeekFrom) -> std::io::Result<u64> {
            let end = self.base + self.bytes.len() as u64;
            self.cursor = match position {
                SeekFrom::Start(offset) => offset,
                SeekFrom::End(delta) => end.wrapping_add(delta as u64),
                SeekFrom::Current(delta) => self.cursor.wrapping_add(delta as u64),
            };
            Ok(self.cursor)
        }
    }

    // Short, uneven repeats, which level 6 and level 9 deflate differently.
    fn word_text() -> Vec<u8> {
        const WORDS: [&str; 12] = [
            "mesh", "bone", "slot", "asset", "tree", "node", "uv", "blend", "shape", "root", "lod",
            "pose",
        ];
        let mut state = 0x9e37_79b9u32;
        (0..6000)
            .map(|_| {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                WORDS[(state % 12) as usize]
            })
            .collect::<Vec<_>>()
            .join(" ")
            .into_bytes()
    }

    fn entries() -> Vec<(&'static str, Vec<u8>, Method)> {
        vec![
            ("Assets/abc", b"stored asset bytes".to_vec(), Method::Stored),
            ("Metadata/abc.mesh", word_text(), Method::Deflated),
            (UNICODE_NAME, b"variant".to_vec(), Method::Stored),
            (
                "R-Main.record",
                b"{\"id\":\"R-Main\"}".to_vec(),
                Method::Deflated,
            ),
        ]
    }

    fn write_entries<W: Write + Seek>(output: W, force_zip64: bool) -> W {
        let mut writer = ZipWriter::new(output);
        for (name, bytes, method) in entries() {
            if force_zip64 {
                let compressed = compress(&bytes, method).unwrap();
                let data = compressed.as_deref().unwrap_or(&bytes);
                writer
                    .write_prepared(name, &bytes, data, method, true)
                    .unwrap();
            } else {
                writer.write_entry(name, &bytes, method).unwrap();
            }
        }
        writer.finish().unwrap()
    }

    fn archive() -> Vec<u8> {
        write_entries(Cursor::new(Vec::new()), false).into_inner()
    }

    fn read_all<R: Read + Seek>(reader: R) -> Vec<(String, Vec<u8>)> {
        let mut archive = ZipReader::new(reader).unwrap();
        (0..archive.len())
            .map(|index| (archive.name(index).to_owned(), archive.read(index).unwrap()))
            .collect()
    }

    fn expected_entries() -> Vec<(String, Vec<u8>)> {
        entries()
            .into_iter()
            .map(|(name, bytes, _)| (name.to_owned(), bytes))
            .collect()
    }

    fn invalid_data_message(bytes: Vec<u8>) -> String {
        let outcome = ZipReader::new(Cursor::new(bytes)).and_then(|mut archive| {
            (0..archive.len()).try_for_each(|index| archive.read(index).map(drop))
        });
        match outcome {
            Err(Error::InvalidData(message)) => message,
            other => panic!("expected InvalidData, got {other:?}"),
        }
    }

    fn find(haystack: &[u8], needle: &[u8]) -> usize {
        haystack
            .windows(needle.len())
            .position(|window| window == needle)
            .unwrap()
    }

    fn put_u32_at(bytes: &mut [u8], offset: usize, value: u32) {
        bytes[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
    }

    // Each hash is of the archive zip 2.4.2 wrote for the same entries.
    #[test]
    fn writes_the_bytes_the_zip_crate_wrote() {
        let plain = archive();
        assert_eq!(
            (
                5467,
                "d8f071e578610e8826ca35a74ff94a9589b9dc3bcbfb993e25ace25d73eb1337"
            ),
            (plain.len(), signature(&plain).as_str())
        );
        let zip64 = write_entries(Cursor::new(Vec::new()), true).into_inner();
        assert_eq!(
            (
                5627,
                "770da8033651f34768c221066618e9f52b3d713938869322f4d710c9f206e042"
            ),
            (zip64.len(), signature(&zip64).as_str())
        );
        let past_four_gib = write_entries(OffsetStream::at(FIVE_GIB), false).bytes;
        assert_eq!(
            (
                5639,
                "9e65619765cf23b0a1bb83ab08673e1011475bb633b5cb258ab2d8f89ed487ac"
            ),
            (past_four_gib.len(), signature(&past_four_gib).as_str())
        );
        let empty = ZipWriter::new(Cursor::new(Vec::new()))
            .finish()
            .unwrap()
            .into_inner();
        assert_eq!(
            (
                22,
                "8739c76e681f900923b900c9df0ef75cf421d39cabb54650c4b9ad19b6a76d85"
            ),
            (empty.len(), signature(&empty).as_str())
        );
    }

    #[test]
    fn reads_back_plain_zip64_and_past_four_gib_archives() {
        assert_eq!(expected_entries(), read_all(Cursor::new(archive())));
        let zip64 = write_entries(Cursor::new(Vec::new()), true);
        assert_eq!(
            expected_entries(),
            read_all(Cursor::new(zip64.into_inner()))
        );
        let mut past_four_gib = write_entries(OffsetStream::at(FIVE_GIB), false);
        past_four_gib.cursor = FIVE_GIB;
        assert_eq!(expected_entries(), read_all(past_four_gib));
    }

    // Flag bit 3, zeroed local sizes and a descriptor, as .NET and Python write to unseekable streams.
    #[test]
    fn reads_entries_with_data_descriptors() {
        let mut writer = ZipWriter::new(Cursor::new(Vec::new()));
        let text = b"described afterwards ".repeat(40);
        writer
            .write_entry("R-Main.record", &text, Method::Deflated)
            .unwrap();
        let mut bytes = writer.finish().unwrap().into_inner();
        let central = find(&bytes, &CENTRAL_HEADER_SIGNATURE.to_le_bytes());
        let crc = u32_at(&bytes, 14);
        let compressed = u32_at(&bytes, 18);
        let uncompressed = u32_at(&bytes, 22);
        bytes[6] |= 1 << 3;
        bytes[central + 8] |= 1 << 3;
        bytes[14..26].fill(0);
        let mut descriptor = Vec::new();
        for value in [0x0807_4b50, crc, compressed, uncompressed] {
            put_u32(&mut descriptor, value);
        }
        bytes.splice(central..central, descriptor);
        let end = bytes.len() - END_BYTES;
        put_u32_at(&mut bytes, end + 16, (central + 16) as u32);
        assert_eq!(
            vec![("R-Main.record".to_owned(), text)],
            read_all(Cursor::new(bytes))
        );
    }

    #[test]
    fn names_follow_the_utf8_flag_and_otherwise_code_page_437() {
        let bytes = archive();
        let names: Vec<String> = read_all(Cursor::new(bytes.clone()))
            .into_iter()
            .map(|(name, _)| name)
            .collect();
        assert_eq!(UNICODE_NAME, names[2]);

        let mut writer = ZipWriter::new(Cursor::new(Vec::new()));
        writer
            .write_entry("Assets/X", b"cp437", Method::Stored)
            .unwrap();
        let mut legacy = writer.finish().unwrap().into_inner();
        for position in [find(&legacy, b"Assets/X"), legacy.len() - END_BYTES - 8] {
            legacy[position + 7] = 0x81;
        }
        assert_eq!("Assets/\u{fc}", read_all(Cursor::new(legacy))[0].0);
    }

    #[test]
    fn a_repeated_name_keeps_its_first_place_and_last_data() {
        let mut writer = ZipWriter::new(Cursor::new(Vec::new()));
        writer.write_entry("a", b"first", Method::Stored).unwrap();
        writer.write_entry("b", b"other", Method::Stored).unwrap();
        assert!(matches!(
            writer.write_entry("a", b"again", Method::Stored),
            Err(Error::InvalidOperation(_))
        ));
        writer.names.clear();
        writer.write_entry("a", b"last", Method::Stored).unwrap();
        let bytes = writer.finish().unwrap().into_inner();
        assert_eq!(
            vec![
                ("a".to_owned(), b"last".to_vec()),
                ("b".to_owned(), b"other".to_vec())
            ],
            read_all(Cursor::new(bytes))
        );
    }

    #[test]
    fn a_dropped_writer_still_ends_its_archive() {
        let mut output = Cursor::new(Vec::new());
        {
            let mut writer = ZipWriter::new(&mut output);
            writer
                .write_entry("Assets/abc", b"kept", Method::Stored)
                .unwrap();
        }
        assert_eq!(
            vec![("Assets/abc".to_owned(), b"kept".to_vec())],
            read_all(Cursor::new(output.into_inner()))
        );
    }

    #[test]
    fn a_corrupt_crc_is_refused() {
        let mut bytes = archive();
        let central = find(&bytes, &CENTRAL_HEADER_SIGNATURE.to_le_bytes());
        bytes[central + 16] ^= 1;
        assert_eq!(
            "Entry Assets/abc fails its CRC-32 check.",
            invalid_data_message(bytes)
        );
    }

    #[test]
    fn corrupt_deflate_data_is_refused() {
        let mut bytes = archive();
        let data = find(&bytes, b"Metadata/abc.mesh") + "Metadata/abc.mesh".len();
        bytes[data..data + 8].fill(0xff);
        assert!(invalid_data_message(bytes)
            .starts_with("Entry Metadata/abc.mesh cannot be decompressed"));
    }

    #[test]
    fn a_truncated_central_directory_is_refused() {
        let mut bytes = archive();
        let end = bytes.len() - END_BYTES;
        bytes[end + 8] += 1;
        bytes[end + 10] += 1;
        assert_eq!(
            "The central directory is truncated at entry 5 of 5.",
            invalid_data_message(bytes)
        );
        let mut cut = archive();
        let central = find(&cut, &CENTRAL_HEADER_SIGNATURE.to_le_bytes());
        cut.truncate(central + 20);
        assert_eq!(
            "The archive has no ZIP end of central directory.",
            invalid_data_message(cut)
        );
    }

    #[test]
    fn an_entry_past_the_end_is_refused() {
        let mut bytes = archive();
        let central = find(&bytes, &CENTRAL_HEADER_SIGNATURE.to_le_bytes());
        put_u32_at(&mut bytes, central + 20, 1 << 20);
        assert_eq!(
            "Entry Assets/abc runs past the end of the archive.",
            invalid_data_message(bytes)
        );
    }

    #[test]
    fn a_wrong_size_is_refused() {
        let mut bytes = archive();
        let central = find(&bytes, &CENTRAL_HEADER_SIGNATURE.to_le_bytes());
        put_u32_at(&mut bytes, central + 24, 19);
        assert_eq!(
            "Entry Assets/abc does not hold the 19 bytes the central directory says.",
            invalid_data_message(bytes)
        );
    }

    #[test]
    fn other_methods_and_encryption_are_not_supported() {
        for (offset, value) in [(10usize, 12u8), (8, 1)] {
            let mut bytes = archive();
            let central = find(&bytes, &CENTRAL_HEADER_SIGNATURE.to_le_bytes());
            bytes[central + offset] = value;
            let mut reader = ZipReader::new(Cursor::new(bytes)).unwrap();
            assert!(matches!(reader.read(0), Err(Error::NotSupported(_))));
        }
    }
}
