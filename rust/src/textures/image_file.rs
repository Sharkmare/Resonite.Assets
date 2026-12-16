use super::gif;
use super::jpeg::{self, JpegInfo};
use super::pixel_image::PixelImage;
use super::png::{self, PngInfo};
use super::webp;
use crate::error::{not_supported, Result};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ImageFileFormat {
    Png,
    Jpeg,
    Gif,
    WebP,
}

impl ImageFileFormat {
    pub fn name(self) -> &'static str {
        match self {
            ImageFileFormat::Png => "png",
            ImageFileFormat::Jpeg => "jpeg",
            ImageFileFormat::Gif => "gif",
            ImageFileFormat::WebP => "webp",
        }
    }
}

// An animated file gives its first frame, and a PNG keeps its tRNS colour as metadata.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct DecodedImageFile {
    pub pixels: PixelImage,
    pub format: ImageFileFormat,
    pub png: Option<PngInfo>,
    pub jpeg: Option<JpegInfo>,
}

const OTHER_FORMATS: [(&str, &[u8]); 6] = [
    ("BMP", b"BM"),
    ("TIFF", &[0x49, 0x49, 0x2A, 0x00]),
    ("TIFF", &[0x4D, 0x4D, 0x00, 0x2A]),
    ("DDS", b"DDS "),
    ("KTX 2", &[0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB]),
    ("OpenEXR", &[0x76, 0x2F, 0x31, 0x01]),
];

// Sniffs the bytes, not the name or MIME type, since textures named .jpg that hold a PNG are common.
pub fn read(file: &[u8]) -> Result<DecodedImageFile> {
    if png::is_png(file) {
        let image = png::read(file)?;
        return Ok(DecodedImageFile {
            pixels: image.pixels,
            format: ImageFileFormat::Png,
            png: Some(image.info),
            jpeg: None,
        });
    }
    if jpeg::is_jpeg(file) {
        let image = jpeg::read(file)?;
        return Ok(DecodedImageFile {
            pixels: image.pixels,
            format: ImageFileFormat::Jpeg,
            png: None,
            jpeg: Some(image.info),
        });
    }
    if gif::is_gif(file) {
        let image = gif::read(file)?;
        let first = image
            .animation
            .frames
            .into_iter()
            .next()
            .map(|frame| frame.canvas);
        if let Some(pixels) = first {
            return Ok(DecodedImageFile {
                pixels,
                format: ImageFileFormat::Gif,
                png: None,
                jpeg: None,
            });
        }
    }
    if webp::is_webp(file) {
        let image = webp::read(file)?;
        let pixels = match (image.still, image.animation) {
            (Some(still), _) => Some(still),
            (None, Some(animation)) => animation
                .frames
                .into_iter()
                .next()
                .map(|frame| frame.canvas),
            (None, None) => None,
        };
        if let Some(pixels) = pixels {
            return Ok(DecodedImageFile {
                pixels,
                format: ImageFileFormat::WebP,
                png: None,
                jpeg: None,
            });
        }
    }
    Err(not_supported(format!(
        "The file is {}; this library decodes PNG, JPEG, GIF and WebP.",
        identify(file)
    )))
}

pub fn read_file(path: impl AsRef<std::path::Path>) -> Result<DecodedImageFile> {
    read(&std::fs::read(path)?)
}

fn identify(file: &[u8]) -> &'static str {
    for (name, signature) in OTHER_FORMATS {
        if file.starts_with(signature) {
            return name;
        }
    }
    "not a recognised image"
}
