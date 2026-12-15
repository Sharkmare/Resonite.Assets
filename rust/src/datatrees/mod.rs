pub mod bson;
pub mod file;
pub mod typed_json;

mod date_time;

pub use date_time::UtcDateTime;

use crate::error::{invalid_data, Result};
use crate::ordered_map::OrderedMap;

// Elements.Core DataTreeNode: the tree a saved object, world or record asset is made of. Int32 and Int64 are kept apart so a tree rewrites to the same BSON; the engine itself reads every integer as long.
#[derive(Clone, Debug, PartialEq)]
pub enum DataTreeNode {
    Dictionary(DataTreeDictionary),
    List(Vec<DataTreeNode>),
    Null,
    Bool(bool),
    Int32(i32),
    Int64(i64),
    Double(f64),
    String(String),
    DateTime(UtcDateTime),
    Binary(Vec<u8>),
}

// Children keep their insertion order, as OrderedDictionary does.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct DataTreeDictionary {
    pub children: OrderedMap<String, DataTreeNode>,
}

impl DataTreeDictionary {
    pub fn new() -> Self {
        Self::default()
    }

    // Dictionary.Add refuses a key that is already there.
    pub fn add(&mut self, key: String, value: DataTreeNode) -> Result<()> {
        if self.children.contains_key(&key) {
            return Err(invalid_data(format!(
                "The data tree dictionary already holds the key '{key}'."
            )));
        }
        self.children.insert(key, value);
        Ok(())
    }

    pub fn get(&self, key: &str) -> Option<&DataTreeNode> {
        self.children.get(key)
    }

    pub fn set(&mut self, key: impl Into<String>, value: DataTreeNode) {
        self.children.insert(key.into(), value);
    }
}

impl DataTreeNode {
    pub fn into_dictionary(self) -> Result<DataTreeDictionary> {
        match self {
            DataTreeNode::Dictionary(dictionary) => Ok(dictionary),
            _ => Err(invalid_data("The root of a data tree is a dictionary.")),
        }
    }
}
