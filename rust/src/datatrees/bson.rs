use std::fmt::Write as _;

use crate::datatrees::{DataTreeDictionary, DataTreeNode, UtcDateTime};
use crate::error::{invalid_data, Result};
use crate::json::MAX_NESTING_DEPTH;

const DOUBLE: u8 = 0x01;
const STRING: u8 = 0x02;
const DOCUMENT: u8 = 0x03;
const ARRAY: u8 = 0x04;
const BINARY: u8 = 0x05;
const BOOLEAN: u8 = 0x08;
const DATE_TIME: u8 = 0x09;
const NULL: u8 = 0x0A;
const INT32: u8 = 0x10;
const INT64: u8 = 0x12;
const GENERIC_BINARY_SUBTYPE: u8 = 0;
const MINIMUM_DOCUMENT_BYTES: i32 = 5;

pub fn read(bson: &[u8]) -> Result<DataTreeDictionary> {
    let mut reader = BsonReader {
        bson,
        position: 0,
        depth: 0,
    };
    let mut root = DataTreeDictionary::new();
    reader.read_document(|key, value| root.add(key.to_owned(), value))?;
    if reader.position != bson.len() {
        return Err(invalid_data(format!(
            "{} bytes follow the BSON document.",
            bson.len() - reader.position
        )));
    }
    Ok(root)
}

pub fn write(root: &DataTreeDictionary) -> Result<Vec<u8>> {
    let mut output = Vec::with_capacity(4096);
    write_dictionary(&mut output, root)?;
    Ok(output)
}

struct BsonReader<'a> {
    bson: &'a [u8],
    position: usize,
    depth: usize,
}

impl<'a> BsonReader<'a> {
    fn take(&mut self, count: usize) -> Result<&[u8]> {
        let end = self
            .position
            .checked_add(count)
            .filter(|end| *end <= self.bson.len());
        let end = end.ok_or_else(|| {
            invalid_data(format!("BSON ends inside an element at {}.", self.position))
        })?;
        let slice = &self.bson[self.position..end];
        self.position = end;
        Ok(slice)
    }

    fn take_array<const N: usize>(&mut self) -> Result<[u8; N]> {
        Ok(self.take(N)?.try_into().expect("take returns N bytes"))
    }

    fn read_i32(&mut self) -> Result<i32> {
        Ok(i32::from_le_bytes(self.take_array()?))
    }

    fn read_i64(&mut self) -> Result<i64> {
        Ok(i64::from_le_bytes(self.take_array()?))
    }

    fn read_document(
        &mut self,
        mut add: impl FnMut(&str, DataTreeNode) -> Result<()>,
    ) -> Result<()> {
        let start = self.position;
        if self.depth == MAX_NESTING_DEPTH {
            return Err(invalid_data(format!(
                "BSON document at {start} is nested deeper than {MAX_NESTING_DEPTH}."
            )));
        }
        self.depth += 1;
        let length = self.read_i32()?;
        let end = start as i64 + i64::from(length);
        if length < MINIMUM_DOCUMENT_BYTES || end > self.bson.len() as i64 {
            return Err(invalid_data(format!(
                "BSON document at {start} claims {length} bytes."
            )));
        }
        loop {
            let kind = self.take_array::<1>()?[0];
            if kind == 0 {
                break;
            }
            let key = self.read_cstring()?;
            let value = self.read_element(kind)?;
            add(key, value)?;
        }
        if self.position as i64 != end {
            return Err(invalid_data(format!(
                "BSON document at {start} ends at {}, its length says {end}.",
                self.position
            )));
        }
        self.depth -= 1;
        Ok(())
    }

    fn read_element(&mut self, kind: u8) -> Result<DataTreeNode> {
        Ok(match kind {
            DOUBLE => DataTreeNode::Double(f64::from_le_bytes(self.take_array()?)),
            STRING => {
                let byte_length = self.read_i32()?;
                if byte_length < 1 || byte_length as usize > self.bson.len() - self.position {
                    return Err(invalid_data(format!(
                        "BSON string at byte {} claims {byte_length} bytes.",
                        self.position - 4
                    )));
                }
                let bytes = self.take(byte_length as usize)?;
                let (terminator, text) = bytes.split_last().expect("length is at least one");
                if *terminator != 0 {
                    return Err(invalid_data("BSON string is not null terminated."));
                }
                DataTreeNode::String(utf8(text)?.to_owned())
            }
            DOCUMENT => {
                let mut dictionary = DataTreeDictionary::new();
                self.read_document(|key, value| dictionary.add(key.to_owned(), value))?;
                DataTreeNode::Dictionary(dictionary)
            }
            ARRAY => {
                let mut list = Vec::new();
                self.read_document(|_, value| {
                    list.push(value);
                    Ok(())
                })?;
                DataTreeNode::List(list)
            }
            BINARY => {
                let stated = self.read_i32()?;
                self.take(1)?;
                let length = usize::try_from(stated)
                    .ok()
                    .filter(|&length| length <= self.bson.len() - self.position)
                    .ok_or_else(|| {
                        invalid_data(format!(
                            "BSON binary at byte {} claims {stated} bytes.",
                            self.position - 5
                        ))
                    })?;
                DataTreeNode::Binary(self.take(length)?.to_vec())
            }
            BOOLEAN => DataTreeNode::Bool(self.take_array::<1>()?[0] != 0),
            DATE_TIME => {
                let position = self.position;
                let milliseconds = self.read_i64()?;
                DataTreeNode::DateTime(UtcDateTime::from_unix_milliseconds(milliseconds).map_err(
                    |_| {
                        invalid_data(format!(
                            "BSON date {milliseconds} ms at byte {position} is outside the range of DateTime."
                        ))
                    },
                )?)
            }
            NULL => DataTreeNode::Null,
            INT32 => DataTreeNode::Int32(self.read_i32()?),
            INT64 => DataTreeNode::Int64(self.read_i64()?),
            other => {
                return Err(invalid_data(format!(
                    "BSON element type 0x{other:02X} does not occur in a data tree."
                )))
            }
        })
    }

    fn read_cstring(&mut self) -> Result<&'a str> {
        let bson = self.bson;
        let rest = &bson[self.position..];
        let terminator = rest
            .iter()
            .position(|byte| *byte == 0)
            .ok_or_else(|| invalid_data("BSON key is not null terminated."))?;
        let key = utf8(&rest[..terminator])?;
        self.position += terminator + 1;
        Ok(key)
    }
}

fn utf8(bytes: &[u8]) -> Result<&str> {
    std::str::from_utf8(bytes)
        .map_err(|error| invalid_data(format!("BSON text is not valid UTF-8: {error}.")))
}

fn write_document(
    output: &mut Vec<u8>,
    write_elements: impl FnOnce(&mut Vec<u8>) -> Result<()>,
) -> Result<()> {
    let start = output.len();
    output.extend_from_slice(&[0; 4]);
    write_elements(output)?;
    output.push(0);
    let length = i32::try_from(output.len() - start)
        .map_err(|_| invalid_data("A BSON document cannot exceed 2 GiB."))?;
    output[start..start + 4].copy_from_slice(&length.to_le_bytes());
    Ok(())
}

fn write_dictionary(output: &mut Vec<u8>, dictionary: &DataTreeDictionary) -> Result<()> {
    write_document(output, |output| {
        dictionary
            .children
            .iter()
            .try_for_each(|(key, value)| write_element(output, key, value))
    })
}

fn write_list(output: &mut Vec<u8>, list: &[DataTreeNode]) -> Result<()> {
    write_document(output, |output| {
        let mut key = String::new();
        list.iter().enumerate().try_for_each(|(index, value)| {
            key.clear();
            write!(key, "{index}").expect("writing to a String does not fail");
            write_element(output, &key, value)
        })
    })
}

fn write_element(output: &mut Vec<u8>, key: &str, node: &DataTreeNode) -> Result<()> {
    let header = |output: &mut Vec<u8>, kind: u8| -> Result<()> {
        if key.contains('\0') {
            return Err(invalid_data(format!(
                "BSON keys cannot contain a null character: '{key}'."
            )));
        }
        output.push(kind);
        output.extend_from_slice(key.as_bytes());
        output.push(0);
        Ok(())
    };
    match node {
        DataTreeNode::Dictionary(dictionary) => {
            header(output, DOCUMENT)?;
            write_dictionary(output, dictionary)?;
        }
        DataTreeNode::List(list) => {
            header(output, ARRAY)?;
            write_list(output, list)?;
        }
        DataTreeNode::Null => header(output, NULL)?,
        DataTreeNode::Bool(flag) => {
            header(output, BOOLEAN)?;
            output.push(u8::from(*flag));
        }
        DataTreeNode::Int32(integer) => {
            header(output, INT32)?;
            output.extend_from_slice(&integer.to_le_bytes());
        }
        DataTreeNode::Int64(integer) => {
            header(output, INT64)?;
            output.extend_from_slice(&integer.to_le_bytes());
        }
        DataTreeNode::Double(number) => {
            header(output, DOUBLE)?;
            output.extend_from_slice(&number.to_le_bytes());
        }
        DataTreeNode::String(text) => {
            header(output, STRING)?;
            output.extend_from_slice(&(text.len() as i32 + 1).to_le_bytes());
            output.extend_from_slice(text.as_bytes());
            output.push(0);
        }
        DataTreeNode::DateTime(time) => {
            header(output, DATE_TIME)?;
            output.extend_from_slice(&time.to_unix_milliseconds().to_le_bytes());
        }
        DataTreeNode::Binary(bytes) => {
            header(output, BINARY)?;
            output.extend_from_slice(&(bytes.len() as i32).to_le_bytes());
            output.push(GENERIC_BINARY_SUBTYPE);
            output.extend_from_slice(bytes);
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trips_every_value_kind_and_keeps_int32_apart() {
        let mut nested = DataTreeDictionary::new();
        nested.set("Bytes", DataTreeNode::Binary(vec![1, 2, 3]));
        let mut root = DataTreeDictionary::new();
        root.set("Int32", DataTreeNode::Int32(-7));
        root.set("Int64", DataTreeNode::Int64(-7));
        root.set(
            "List",
            DataTreeNode::List(vec![
                DataTreeNode::Null,
                DataTreeNode::Bool(true),
                DataTreeNode::Double(0.5),
            ]),
        );
        root.set("Text", DataTreeNode::String("Schl\u{fc}ssel".into()));
        root.set(
            "When",
            DataTreeNode::DateTime(UtcDateTime::from_unix_milliseconds(-1).unwrap()),
        );
        root.set("Nested", DataTreeNode::Dictionary(nested));
        let written = write(&root).unwrap();
        assert_eq!(root, read(&written).unwrap());
    }

    #[test]
    fn array_keys_count_up_and_are_checked_as_utf8() {
        let mut root = DataTreeDictionary::new();
        let entries = (0..12).map(|_| DataTreeNode::Null).collect();
        root.set("L", DataTreeNode::List(entries));
        let mut written = write(&root).unwrap();
        assert!(written
            .windows(4)
            .any(|bytes| bytes == [NULL, b'1', b'1', 0]));
        let first = written.iter().position(|byte| *byte == b'0').unwrap();
        written[first] = 0xFF;
        assert!(read(&written).is_err());
    }

    #[test]
    fn refuses_trailing_bytes_duplicate_keys_and_bad_lengths() {
        let mut root = DataTreeDictionary::new();
        root.set("A", DataTreeNode::Int32(1));
        let mut written = write(&root).unwrap();
        written.push(0);
        assert!(read(&written).is_err());

        let duplicated = [
            19, 0, 0, 0, INT32, b'A', 0, 1, 0, 0, 0, INT32, b'A', 0, 2, 0, 0, 0, 0,
        ];
        assert!(read(&duplicated).is_err());
        assert!(read(&[4, 0, 0, 0]).is_err());
        assert!(read(&[9, 0, 0, 0, STRING, b'A', 0, 0x7F, 0x7F]).is_err());
    }

    #[test]
    fn refuses_nesting_past_the_depth_bound_and_reads_up_to_it() {
        let nested = |levels: usize| {
            let mut root = DataTreeDictionary::new();
            for _ in 1..levels {
                let mut parent = DataTreeDictionary::new();
                parent.set("Child", DataTreeNode::Dictionary(root));
                root = parent;
            }
            write(&root).unwrap()
        };
        crate::testing::with_deep_stack(move || {
            assert!(read(&nested(MAX_NESTING_DEPTH)).is_ok());
            assert!(read(&nested(MAX_NESTING_DEPTH + 1)).is_err());
        });
    }
}
