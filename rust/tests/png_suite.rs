mod common;

use resonite_assets::textures::pixel_image::PixelImage;
use resonite_assets::textures::png::{self, PngColourType};
use resonite_assets::Error;

fn names() -> Vec<String> {
    let mut names = common::stems_with_extension("pngsuite", "png");
    names.retain(|name| name != "PngSuite");
    names
}

fn read(name: &str) -> png::PngImage {
    png::read_file(common::fixture(&format!("pngsuite/{name}.png")))
        .unwrap_or_else(|error| panic!("{name}: {error}"))
}

fn character(name: &str, index: usize) -> char {
    name.as_bytes()[index] as char
}

#[test]
fn every_corrupt_file_is_refused() {
    let corrupt: Vec<String> = names()
        .into_iter()
        .filter(|name| name.starts_with('x'))
        .collect();
    assert_eq!(14, corrupt.len());
    for name in corrupt {
        let outcome = png::read_file(common::fixture(&format!("pngsuite/{name}.png")));
        assert!(
            matches!(outcome, Err(Error::InvalidData(_) | Error::NotSupported(_))),
            "{name}: {outcome:?}"
        );
    }
}

#[test]
fn every_valid_file_reads_with_the_header_its_name_gives() {
    let valid: Vec<String> = names()
        .into_iter()
        .filter(|name| !name.starts_with('x'))
        .collect();
    assert!(valid.len() > 100);
    for name in valid {
        let info = read(&name).info;
        assert_eq!(character(&name, 3) == 'i', info.interlaced, "{name}");
        let code = character(&name, 4).to_digit(10).unwrap() as u8;
        assert_eq!(
            PngColourType::from_code(code),
            Some(info.colour_type),
            "{name}"
        );
        assert_eq!(
            name[6..8].parse::<usize>().unwrap(),
            info.bit_depth,
            "{name}"
        );
    }
}

fn same_image_pairs() -> Vec<(String, String)> {
    let mut pairs = Vec::new();
    for name in names() {
        if name.starts_with("basi") || name.starts_with("oi") {
            pairs.push((name.clone(), format!("basn{}", &name[4..])));
        }
        if character(&name, 0) == 's' && character(&name, 3) == 'i' {
            pairs.push((name.clone(), format!("{}n{}", &name[..3], &name[4..])));
        }
        if name.starts_with('z') && name != "z00n2c08" {
            pairs.push((name.clone(), "z00n2c08".to_owned()));
        }
    }
    pairs
}

// The same image stored two ways must read to the same samples.
#[test]
fn one_image_stored_two_ways_reads_the_same() {
    let pairs = same_image_pairs();
    assert!(pairs.len() > 30);
    for (name, reference) in pairs {
        let first: PixelImage = read(&name).pixels;
        let second: PixelImage = read(&reference).pixels;
        assert!(
            first.same_samples(&second),
            "{name} differs from {reference}"
        );
    }
}
