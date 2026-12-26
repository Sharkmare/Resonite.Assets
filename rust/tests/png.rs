use std::io::{Read, Write};

use flate2::read::ZlibDecoder;
use flate2::write::ZlibEncoder;
use flate2::{Compression, Crc};
use resonite_assets::textures::pixel_image::{PixelImage, PixelLayout};
use resonite_assets::textures::png::{
    self, PngColourType, PngFilterChoice, PngInfo, PngWriteOptions, SIGNATURE,
};
use resonite_assets::Error;

const SIZES: [(usize, usize); 5] = [(1, 1), (2, 3), (7, 5), (9, 9), (33, 17)];
const ALL_LAYOUTS: [PixelLayout; 4] = [
    PixelLayout::Gray,
    PixelLayout::GrayAlpha,
    PixelLayout::Rgb,
    PixelLayout::Rgba,
];
const ALL_FILTERS: [PngFilterChoice; 6] = [
    PngFilterChoice::Adaptive,
    PngFilterChoice::None,
    PngFilterChoice::Sub,
    PngFilterChoice::Up,
    PngFilterChoice::Average,
    PngFilterChoice::Paeth,
];

fn next_random(state: &mut u64) -> u8 {
    *state ^= *state << 13;
    *state ^= *state >> 7;
    *state ^= *state << 17;
    (*state >> 24) as u8
}

fn noise(
    width: usize,
    height: usize,
    layout: PixelLayout,
    bit_depth: usize,
    seed: u64,
) -> PixelImage {
    let mut image = PixelImage::new(width, height, layout, bit_depth).unwrap();
    let mut state = seed * 2654435761 + 88172645463325252;
    for slot in image.samples.iter_mut() {
        *slot = next_random(&mut state);
    }
    image
}

fn write_chunk(file: &mut Vec<u8>, name: &str, data: &[u8]) {
    file.extend_from_slice(&(data.len() as u32).to_be_bytes());
    file.extend_from_slice(name.as_bytes());
    file.extend_from_slice(data);
    let mut crc = Crc::new();
    crc.update(name.as_bytes());
    crc.update(data);
    file.extend_from_slice(&crc.sum().to_be_bytes());
}

fn zlib(data: &[u8]) -> Vec<u8> {
    let mut encoder = ZlibEncoder::new(Vec::new(), Compression::default());
    encoder.write_all(data).unwrap();
    encoder.finish().unwrap()
}

// Built chunk by chunk, so a test says exactly what the file holds, even what a writer refuses.
fn build_png(
    width: u32,
    height: u32,
    bit_depth: u8,
    colour_type: u8,
    filtered_rows: &[u8],
    interlaced: bool,
    before_data: &[(&str, &[u8])],
) -> Vec<u8> {
    let mut file = SIGNATURE.to_vec();
    let mut header = Vec::new();
    header.extend_from_slice(&width.to_be_bytes());
    header.extend_from_slice(&height.to_be_bytes());
    header.extend_from_slice(&[bit_depth, colour_type, 0, 0, interlaced as u8]);
    write_chunk(&mut file, "IHDR", &header);
    for (name, data) in before_data {
        write_chunk(&mut file, name, data);
    }
    write_chunk(&mut file, "IDAT", &zlib(filtered_rows));
    write_chunk(&mut file, "IEND", &[]);
    file
}

fn plain(width: u32, height: u32, bit_depth: u8, colour: PngColourType, rows: &[u8]) -> Vec<u8> {
    build_png(width, height, bit_depth, colour as u8, rows, false, &[])
}

fn chunk_offset(file: &[u8], name: &str) -> usize {
    let mut position = SIGNATURE.len();
    while position < file.len() {
        let length = u32::from_be_bytes(file[position..position + 4].try_into().unwrap()) as usize;
        if &file[position + 4..position + 8] == name.as_bytes() {
            return position;
        }
        position += 12 + length;
    }
    panic!("No {name} chunk.");
}

fn chunk_length(file: &[u8], offset: usize) -> usize {
    u32::from_be_bytes(file[offset..offset + 4].try_into().unwrap()) as usize
}

fn refresh_crc(file: &mut [u8], offset: usize) {
    let length = chunk_length(file, offset);
    let mut crc = Crc::new();
    crc.update(&file[offset + 4..offset + 8 + length]);
    file[offset + 8 + length..offset + 12 + length].copy_from_slice(&crc.sum().to_be_bytes());
}

fn invalid_data_message(result: Result<png::PngImage, Error>) -> String {
    match result {
        Err(Error::InvalidData(message)) => message,
        other => panic!("expected invalid data, got {other:?}"),
    }
}

#[test]
fn read_of_write_gives_back_every_sample() {
    let mut cases: Vec<(PixelLayout, usize, PngFilterChoice, bool)> = Vec::new();
    for layout in ALL_LAYOUTS {
        for depth in [8, 16] {
            for filter in ALL_FILTERS {
                cases.push((layout, depth, filter, false));
            }
            cases.push((layout, depth, PngFilterChoice::Adaptive, true));
        }
    }
    for (layout, bit_depth, filter, interlaced) in cases {
        for (width, height) in SIZES {
            let image = noise(
                width,
                height,
                layout,
                bit_depth,
                (width * 31 + height) as u64,
            );
            let options = PngWriteOptions {
                filter,
                interlaced,
                ..PngWriteOptions::default()
            };
            let file = png::write(&image, &options).unwrap();
            let read = png::read(&file).unwrap();
            assert!(
                image.same_samples(&read.pixels),
                "{width}x{height} {layout:?} {bit_depth}-bit {filter:?} interlaced {interlaced}"
            );
            assert_eq!(interlaced, read.info.interlaced);
            assert_eq!(bit_depth, read.info.bit_depth);
        }
    }
}

#[test]
fn adaptive_filtering_uses_more_than_one_filter_on_a_mixed_image() {
    let mut image = PixelImage::new(64, 64, PixelLayout::Rgb, 8).unwrap();
    let mut state = 7u64 * 2654435761 + 88172645463325252;
    for y in 0..64 {
        for x in 0..64 * 3 {
            image.samples[y * 192 + x] = if y < 32 {
                (x + y) as u8
            } else {
                next_random(&mut state)
            };
        }
    }
    let file = png::write(&image, &PngWriteOptions::default()).unwrap();
    let idat = chunk_offset(&file, "IDAT");
    let length = chunk_length(&file, idat);
    let mut raw = vec![0u8; 64 * 193];
    ZlibDecoder::new(&file[idat + 8..idat + 8 + length])
        .read_exact(&mut raw)
        .unwrap();
    let mut filters: Vec<u8> = (0..64).map(|row| raw[row * 193]).collect();
    filters.sort();
    filters.dedup();
    assert!(filters.len() > 1, "Every row used filter {}.", filters[0]);
    assert!(image.same_samples(&png::read(&file).unwrap().pixels));
}

#[test]
fn metadata_is_read_and_written_back_without_being_applied() {
    let image = noise(5, 4, PixelLayout::Rgb, 16, 3);
    let profile = b"not a real profile, only bytes to carry".to_vec();
    let mut metadata = PngInfo::new(PngColourType::Rgb, 16);
    metadata.gamma = Some(45455);
    metadata.srgb_intent = Some(1);
    metadata.icc_profile_name = Some("Test profile".to_owned());
    metadata.icc_profile = Some(profile.clone());
    metadata.transparent_colour = Some(vec![1, 2, 3]);
    let options = PngWriteOptions {
        metadata: Some(metadata),
        ..PngWriteOptions::default()
    };
    let read = png::read(&png::write(&image, &options).unwrap()).unwrap();
    assert!(image.same_samples(&read.pixels));
    assert_eq!(Some(45455), read.info.gamma);
    assert_eq!(Some(1), read.info.srgb_intent);
    assert_eq!(Some("Test profile".to_owned()), read.info.icc_profile_name);
    assert_eq!(Some(profile), read.info.icc_profile);
    assert_eq!(Some(vec![1, 2, 3]), read.info.transparent_colour);
}

#[test]
fn gray_below_8_bits_is_scaled_by_repeating_its_bits() {
    for (bit_depth, row, expected) in [
        (1u8, vec![0b1010_0000u8], vec![255u8, 0, 255]),
        (2, vec![0b0001_1011], vec![0, 85, 170]),
        (4, vec![0x0F, 0x80], vec![0, 255, 136]),
    ] {
        let mut rows = vec![0u8];
        rows.extend(row);
        let file = plain(3, 1, bit_depth, PngColourType::Gray, &rows);
        let read = png::read(&file).unwrap();
        assert_eq!(PixelLayout::Gray, read.pixels.layout);
        assert_eq!(8, read.pixels.bit_depth);
        assert_eq!(expected, read.pixels.samples, "{bit_depth}-bit");
    }
}

#[test]
fn a_palette_image_with_trns_becomes_rgba_and_entries_past_trns_are_opaque() {
    let palette = [10u8, 20, 30, 40, 50, 60, 70, 80, 90];
    let file = build_png(
        3,
        1,
        2,
        3,
        &[0, 0b0001_1000],
        false,
        &[("PLTE", &palette), ("tRNS", &[128])],
    );
    let read = png::read(&file).unwrap();
    assert_eq!(PixelLayout::Rgba, read.pixels.layout);
    assert_eq!(
        vec![10u8, 20, 30, 128, 40, 50, 60, 255, 70, 80, 90, 255],
        read.pixels.samples
    );
}

#[test]
fn a_palette_index_past_the_palette_is_refused() {
    let file = build_png(1, 1, 8, 3, &[0, 2], false, &[("PLTE", &[1, 2, 3, 4, 5, 6])]);
    let message = invalid_data_message(png::read(&file));
    assert!(message.contains("palette index 2"), "{message}");
}

#[test]
fn a_trns_colour_becomes_alpha_only_when_asked() {
    let file = build_png(3, 1, 4, 0, &[0, 0x5F, 0x50], false, &[("tRNS", &[0, 5])]);
    let read = png::read(&file).unwrap();
    assert_eq!(PixelLayout::Gray, read.pixels.layout);
    assert_eq!(vec![85u8, 255, 85], read.pixels.samples);
    assert_eq!(
        vec![85u8, 0, 255, 255, 85, 0],
        read.with_transparent_colour_as_alpha().unwrap().samples
    );
}

#[test]
fn adam7_with_empty_passes_reads_the_same_as_plain() {
    for (width, height) in [(1, 1), (1, 9), (9, 1), (3, 2), (8, 8)] {
        let image = noise(width, height, PixelLayout::Rgba, 8, (width + height) as u64);
        let plain_file = png::write(&image, &PngWriteOptions::default()).unwrap();
        let interlaced_options = PngWriteOptions {
            interlaced: true,
            ..PngWriteOptions::default()
        };
        let interlaced_file = png::write(&image, &interlaced_options).unwrap();
        let plain_pixels = png::read(&plain_file).unwrap().pixels;
        let interlaced_pixels = png::read(&interlaced_file).unwrap().pixels;
        assert!(
            plain_pixels.same_samples(&interlaced_pixels),
            "{width}x{height}"
        );
    }
}

#[test]
fn a_damaged_chunk_fails_its_crc() {
    let mut file = png::write(
        &noise(8, 8, PixelLayout::Rgb, 8, 1),
        &PngWriteOptions::default(),
    )
    .unwrap();
    let offset = chunk_offset(&file, "IDAT") + 10;
    file[offset] ^= 0x01;
    let message = invalid_data_message(png::read(&file));
    assert!(message.contains("IDAT"), "{message}");
    assert!(message.contains("CRC"), "{message}");
}

#[test]
fn a_damaged_ancillary_chunk_is_dropped_by_name_and_the_image_kept() {
    let image = noise(3, 3, PixelLayout::Rgb, 8, 2);
    let mut metadata = PngInfo::new(PngColourType::Rgb, 8);
    metadata.gamma = Some(45455);
    let options = PngWriteOptions {
        metadata: Some(metadata),
        ..PngWriteOptions::default()
    };
    let mut file = png::write(&image, &options).unwrap();
    let offset = chunk_offset(&file, "gAMA") + 8;
    file[offset] ^= 0x01;
    let read = png::read(&file).unwrap();
    assert!(image.same_samples(&read.pixels));
    assert_eq!(None, read.info.gamma);
    assert_eq!(vec!["gAMA".to_owned()], read.info.damaged_chunks);
}

fn corrupt_last_zlib_byte(file: &mut [u8]) {
    let idat = chunk_offset(file, "IDAT");
    let length = chunk_length(file, idat);
    file[idat + 8 + length - 1] ^= 0xFF;
    refresh_crc(file, idat);
}

#[test]
fn damaged_image_data_with_a_valid_crc_fails_the_zlib_check() {
    let rows = vec![0u8; 4 * (1 + 4)];
    let mut file = plain(4, 4, 8, PngColourType::Gray, &rows);
    corrupt_last_zlib_byte(&mut file);
    assert!(matches!(png::read(&file), Err(Error::InvalidData(_))));
}

#[test]
fn image_data_is_read_through_to_the_zlib_checksum_past_extra_bytes() {
    let rows = vec![0u8; 2 * (1 + 2) + 4096];
    let mut file = plain(2, 2, 8, PngColourType::Gray, &rows);
    assert_eq!(vec![0u8; 4], png::read(&file).unwrap().pixels.samples);
    corrupt_last_zlib_byte(&mut file);
    assert!(matches!(png::read(&file), Err(Error::InvalidData(_))));
}

#[test]
fn paeth_breaks_a_tie_between_above_and_upper_left_towards_above() {
    let file = plain(2, 2, 8, PngColourType::Gray, &[0, 10, 8, 4, 1, 0]);
    assert_eq!(
        vec![10u8, 8, 11, 8],
        png::read(&file).unwrap().pixels.samples
    );
}

#[test]
fn paeth_breaks_the_same_tie_on_whole_pixels() {
    for (colour, channels) in [(PngColourType::Rgb, 3usize), (PngColourType::Rgba, 4)] {
        let pixels = |values: &[u8]| -> Vec<u8> {
            values
                .iter()
                .flat_map(|&value| std::iter::repeat_n(value, channels))
                .collect()
        };
        let mut rows = vec![0u8];
        rows.extend(pixels(&[10, 8, 8]));
        rows.push(4);
        rows.extend(pixels(&[1, 0, 0]));
        let file = plain(3, 2, 8, colour, &rows);
        assert_eq!(
            pixels(&[10, 8, 8, 11, 8, 8]),
            png::read(&file).unwrap().pixels.samples,
            "{colour:?}"
        );
    }
}

#[test]
fn too_little_image_data_is_refused() {
    let file = plain(4, 4, 8, PngColourType::Gray, &[0u8; 3 * 5]);
    let message = invalid_data_message(png::read(&file));
    assert!(message.contains("fewer than"), "{message}");
}

#[test]
fn a_filter_type_past_4_is_refused() {
    let file = plain(1, 1, 8, PngColourType::Gray, &[5, 0]);
    let message = invalid_data_message(png::read(&file));
    assert!(message.contains("filter type 5"), "{message}");
}

#[test]
fn an_unknown_critical_chunk_is_refused_by_name_and_an_unknown_ancillary_one_is_skipped() {
    let critical = build_png(1, 1, 8, 0, &[0, 7], false, &[("ZZZZ", &[1])]);
    match png::read(&critical) {
        Err(Error::NotSupported(message)) => assert!(message.contains("ZZZZ"), "{message}"),
        other => panic!("expected not supported, got {other:?}"),
    }
    let ancillary = build_png(1, 1, 8, 0, &[0, 7], false, &[("zzZz", &[1])]);
    let read = png::read(&ancillary).unwrap();
    assert_eq!(vec!["zzZz".to_owned()], read.info.skipped_chunks);
    assert_eq!(vec![7u8], read.pixels.samples);
}

#[test]
fn a_depth_the_colour_type_does_not_allow_is_refused() {
    for (colour_type, bit_depth) in [(2u8, 4u8), (3, 16), (0, 3)] {
        let file = build_png(
            1,
            1,
            bit_depth,
            colour_type,
            &[0, 0, 0, 0, 0, 0, 0],
            false,
            &[],
        );
        let message = invalid_data_message(png::read(&file));
        assert!(
            message.contains(&format!("bit depth {bit_depth}")),
            "{message}"
        );
    }
}

#[test]
fn a_wrong_signature_is_refused() {
    let mut file = png::write(
        &noise(2, 2, PixelLayout::Gray, 8, 1),
        &PngWriteOptions::default(),
    )
    .unwrap();
    file[4] = b'\n';
    assert!(matches!(png::read(&file), Err(Error::InvalidData(_))));
}

#[test]
fn sixteen_bit_samples_keep_their_low_byte_in_rgba_floats() {
    let image = PixelImage::from_samples(1, 1, PixelLayout::Gray, 16, vec![0x12, 0x34]).unwrap();
    let file = png::write(&image, &PngWriteOptions::default()).unwrap();
    let floats = png::read(&file).unwrap().pixels.to_rgba_image().unwrap();
    assert_eq!(0x1234 as f32 / 65535f32, floats.pixels[0]);
    assert_eq!(1f32, floats.pixels[3]);
}

#[test]
fn an_icc_profile_is_inflated_only_to_its_limit() {
    for (length, refused) in [(64usize << 20, false), ((64 << 20) + 1, true)] {
        let mut info = png::PngInfo::new(png::PngColourType::Gray, 8);
        info.icc_profile = Some(vec![0; length]);
        let options = png::PngWriteOptions {
            metadata: Some(info),
            ..Default::default()
        };
        let image = PixelImage::new(1, 1, PixelLayout::Gray, 8).unwrap();
        let file = png::write(&image, &options).unwrap();
        match png::read(&file) {
            Ok(read) => assert_eq!(
                (false, Some(length)),
                (refused, read.info.icc_profile.map(|profile| profile.len()))
            ),
            Err(error) => {
                assert!(refused && error.to_string().contains("iCCP profile inflates past"))
            }
        }
    }
}
