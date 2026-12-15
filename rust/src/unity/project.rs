//! The assets a scene graph resolves against: imported packages, or a project folder on disk.

use std::cell::RefCell;
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::rc::Rc;

use super::documents::UnityFile;
use super::guid_map::GuidMap;
use super::package::UnityPackage;
use super::yaml::YamlNode;
use crate::error::{invalid_data, Result};

const MODEL_EXTENSIONS: [&str; 10] = [
    ".fbx", ".obj", ".dae", ".blend", ".3ds", ".max", ".ma", ".mb", ".dxf", ".skp",
];

enum Holding {
    /// A package's bytes, as read: None where the package was read without them.
    Packaged {
        asset: Option<Vec<u8>>,
        meta: Option<Vec<u8>>,
    },
    OnDisk(PathBuf),
}

pub struct UnityProject {
    pub guid_map: GuidMap,
    holdings: HashMap<String, Holding>,
    files: RefCell<HashMap<String, Rc<UnityFile>>>,
    metas: RefCell<HashMap<String, Option<Rc<YamlNode>>>>,
}

impl UnityProject {
    fn new(guid_map: GuidMap, holdings: HashMap<String, Holding>) -> UnityProject {
        UnityProject {
            guid_map,
            holdings,
            files: RefCell::new(HashMap::new()),
            metas: RefCell::new(HashMap::new()),
        }
    }

    /// A GUID two packages ship keeps the first package's asset, as GuidMap::merge keeps its path.
    pub fn from_packages(packages: &[&UnityPackage]) -> UnityProject {
        let maps: Vec<GuidMap> = packages.iter().map(|package| package.guid_map()).collect();
        let mut holdings = HashMap::new();
        for package in packages {
            for entry in &package.entries {
                holdings
                    .entry(entry.guid.clone())
                    .or_insert_with(|| Holding::Packaged {
                        asset: entry.asset.clone(),
                        meta: entry.meta.clone(),
                    });
            }
        }
        UnityProject::new(GuidMap::merge(&maps), holdings)
    }

    pub fn from_folder(project_directory: impl AsRef<Path>) -> Result<UnityProject> {
        let guid_map = GuidMap::from_project(&project_directory)?;
        let holdings = guid_map
            .paths
            .iter()
            .map(|(guid, path)| {
                (
                    guid.clone(),
                    Holding::OnDisk(project_directory.as_ref().join(path)),
                )
            })
            .collect();
        Ok(UnityProject::new(guid_map, holdings))
    }

    pub fn path_of(&self, guid: &str) -> Option<&str> {
        self.guid_map.path_of(guid)
    }

    pub fn guid_at(&self, path: &str) -> Option<&str> {
        self.guid_map
            .paths
            .iter()
            .find(|(_, asset_path)| asset_path.as_str() == path)
            .map(|(guid, _)| guid.as_str())
    }

    pub fn is_model(&self, guid: &str) -> Result<bool> {
        let Some(path) = self.path_of(guid) else {
            return Ok(false);
        };
        let lowered = path.to_lowercase();
        let file_name = lowered.rsplit('/').next().unwrap_or_default();
        // As Path.GetExtension reads it: from the file name's last dot, a leading one included.
        let extension = file_name.rfind('.').map(|dot| &file_name[dot..]);
        if extension.is_some_and(|extension| MODEL_EXTENSIONS.contains(&extension)) {
            return Ok(true);
        }
        Ok(self
            .meta(guid)?
            .is_some_and(|meta| meta.get("ModelImporter").is_some()))
    }

    pub fn asset(&self, guid: &str) -> Result<Option<Vec<u8>>> {
        Ok(match self.holdings.get(guid) {
            Some(Holding::Packaged { asset, .. }) => asset.clone(),
            Some(Holding::OnDisk(path)) if path.is_file() => Some(std::fs::read(path)?),
            _ => None,
        })
    }

    fn meta_bytes(&self, guid: &str) -> Result<Option<Vec<u8>>> {
        Ok(match self.holdings.get(guid) {
            Some(Holding::Packaged { meta, .. }) => meta.clone(),
            Some(Holding::OnDisk(path)) => {
                let mut meta = path.clone().into_os_string();
                meta.push(".meta");
                let meta = PathBuf::from(meta);
                if meta.is_file() {
                    Some(std::fs::read(meta)?)
                } else {
                    None
                }
            }
            None => None,
        })
    }

    /// The asset's .meta import settings, or None when the project has none for it.
    pub fn meta(&self, guid: &str) -> Result<Option<Rc<YamlNode>>> {
        if let Some(meta) = self.metas.borrow().get(guid) {
            return Ok(meta.clone());
        }
        let meta = match self.meta_bytes(guid)? {
            Some(bytes) => {
                let source = format!("{}.meta", self.path_of(guid).unwrap_or(guid));
                Some(Rc::new(UnityFile::read_meta(&bytes, &source)?))
            }
            None => None,
        };
        self.metas
            .borrow_mut()
            .insert(guid.to_owned(), meta.clone());
        Ok(meta)
    }

    /// The documents of a text-serialized asset, refused by name when the project does not hold its bytes.
    pub fn read_file(&self, guid: &str) -> Result<Rc<UnityFile>> {
        if let Some(file) = self.files.borrow().get(guid) {
            return Ok(file.clone());
        }
        let source = self.path_of(guid).unwrap_or(guid).to_owned();
        let Some(bytes) = self.asset(guid)? else {
            return Err(invalid_data(format!(
                "{source}: the project holds no bytes for this asset (a package read without them, or a missing file)."
            )));
        };
        let file = Rc::new(UnityFile::read(&bytes, &source)?);
        self.files
            .borrow_mut()
            .insert(guid.to_owned(), file.clone());
        Ok(file)
    }
}
