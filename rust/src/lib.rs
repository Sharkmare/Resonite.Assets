pub mod animations;
mod base64;
pub mod binary;
pub mod compression;
pub mod conversion;
pub mod datatrees;
mod engine_import;
pub mod error;
pub mod fbx;
pub mod gltf;
pub mod import_checks;
pub mod json;
pub mod meshes;
pub mod ordered_map;
pub mod packages;
pub mod textures;
pub mod unity;
pub mod values;

pub use error::{Error, Result};

#[cfg(test)]
mod testing {
    const DEEP_STACK_BYTES: usize = 256 << 20;

    // Runs a check that nests to the library's depth bound, which a debug test thread's stack cannot hold.
    pub fn with_deep_stack(check: impl FnOnce() + Send + 'static) {
        let worker = std::thread::Builder::new()
            .stack_size(DEEP_STACK_BYTES)
            .spawn(check)
            .unwrap();
        if let Err(panic) = worker.join() {
            std::panic::resume_unwind(panic);
        }
    }
}
