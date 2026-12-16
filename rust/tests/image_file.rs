mod common;

use resonite_assets::textures::image_file::{self, ImageFileFormat};
use resonite_assets::Error;

#[test]
fn the_bytes_decide_the_format_not_the_name() {
    for (path, format) in [
        ("pngsuite/basn2c08.png", ImageFileFormat::Png),
        ("jpeg/colour_420.jpg", ImageFileFormat::Jpeg),
        ("gif/pillow_four_frames.gif", ImageFileFormat::Gif),
        ("webp/gradient_method_6.webp", ImageFileFormat::WebP),
    ] {
        let decoded = image_file::read(&common::read_fixture(path)).unwrap();
        assert_eq!(format, decoded.format, "{path}");
        assert_eq!(
            decoded.format == ImageFileFormat::Png,
            decoded.png.is_some(),
            "{path}"
        );
        assert_eq!(
            decoded.format == ImageFileFormat::Jpeg,
            decoded.jpeg.is_some(),
            "{path}"
        );
    }
}

#[test]
fn other_formats_are_named_in_the_refusal() {
    for (bytes, name) in [
        (b"BM\0\0\0\0".to_vec(), "BMP"),
        (b"DDS \0\0\0\0".to_vec(), "DDS"),
        (vec![0x49, 0x49, 0x2A, 0x00, 0, 0], "TIFF"),
        (b"nothing at all".to_vec(), "not a recognised image"),
    ] {
        match image_file::read(&bytes) {
            Err(Error::NotSupported(message)) => {
                assert!(message.contains(name), "{name}: {message}")
            }
            other => panic!("{name}: expected not supported, got {other:?}"),
        }
    }
}
