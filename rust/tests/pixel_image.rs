use resonite_assets::textures::metallic_map::{
    from_gltf_metallic_roughness, GltfMetallicMapOptions,
};
use resonite_assets::textures::dds::DdsStorage;
use resonite_assets::textures::pixel_image::{PixelImage, PixelLayout};
use resonite_assets::textures::{png, RgbaImage};

fn put(image: &mut PixelImage, sample_index: usize, value: usize, bit_depth: usize) {
    if bit_depth == 8 {
        image.samples[sample_index] = value as u8;
        return;
    }
    image.samples[sample_index * 2] = (value >> 8) as u8;
    image.samples[sample_index * 2 + 1] = value as u8;
}

// Every sample value of the depth once in each channel, read as RGBA.
fn every_sample(bit_depth: usize) -> PixelImage {
    let count = 1usize << bit_depth;
    let side = if bit_depth == 8 { 16 } else { 256 };
    let mut image = PixelImage::new(side, count / side, PixelLayout::Rgba, bit_depth).unwrap();
    for index in 0..count {
        put(&mut image, index * 4, index, bit_depth);
        put(&mut image, index * 4 + 1, count - 1 - index, bit_depth);
        put(&mut image, index * 4 + 2, index * 7 % count, bit_depth);
        put(&mut image, index * 4 + 3, index * 13 % count, bit_depth);
    }
    image
}

fn only_sample(value: f32, bit_depth: usize) -> u32 {
    let image = RgbaImage::from_pixels(1, 1, vec![value, 0.0, 0.0, 0.0]).unwrap();
    PixelImage::from_rgba_image(&image, bit_depth)
        .unwrap()
        .sample(0, 0, 0)
}

fn bit_decrement(value: f32) -> f32 {
    f32::from_bits(value.to_bits() - 1)
}

fn bit_increment(value: f32) -> f32 {
    f32::from_bits(value.to_bits() + 1)
}

#[test]
fn every_sample_comes_back_from_floats_unchanged() {
    for bit_depth in [8, 16] {
        let original = every_sample(bit_depth);
        let back =
            PixelImage::from_rgba_image(&original.to_rgba_image().unwrap(), bit_depth).unwrap();
        assert!(back.same_samples(&original), "{bit_depth} bits");
    }
}

#[test]
fn eight_bit_samples_become_floats_that_bgra8_holds_exactly() {
    let floats = every_sample(8).to_rgba_image().unwrap();
    assert!(DdsStorage::Bgra8.holds_exactly(&floats));
}

#[test]
fn values_round_to_the_nearest_sample_with_halves_up() {
    for (value, bit_depth, expected) in [
        (0.0, 8, 0),
        (1.0, 8, 255),
        (0.5, 8, 128),
        (0.5, 16, 32768),
        (1.0, 16, 65535),
    ] {
        assert_eq!(
            expected,
            only_sample(value, bit_depth),
            "{value} at {bit_depth}"
        );
    }
}

#[test]
fn just_below_a_half_rounds_down() {
    assert_eq!(127, only_sample(bit_decrement(0.5), 8));
    assert_eq!(32767, only_sample(bit_decrement(0.5), 16));
}

#[test]
fn a_value_a_hair_inside_a_step_stays_on_its_sample() {
    for bit_depth in [8, 16] {
        let max = ((1u32 << bit_depth) - 1) as f32;
        assert_eq!(3, only_sample(bit_decrement(3.0 / max), bit_depth));
        assert_eq!(3, only_sample(bit_increment(3.0 / max), bit_depth));
    }
}

#[test]
fn negative_zero_is_zero() {
    assert_eq!(0, only_sample(-0.0, 8));
}

#[test]
fn a_value_outside_zero_to_one_is_refused_not_clamped() {
    for value in [
        -1e-7f32,
        1.0000001,
        f32::NAN,
        f32::INFINITY,
        f32::NEG_INFINITY,
    ] {
        let image =
            RgbaImage::from_pixels(2, 1, vec![0.0, 0.0, 0.0, 0.0, 0.0, 0.0, value, 0.0]).unwrap();
        let refusal = PixelImage::from_rgba_image(&image, 8).unwrap_err();
        assert!(
            refusal.to_string().contains("Texel (1, 0) channel 2"),
            "{value}: {refusal}"
        );
    }
}

#[test]
fn depths_other_than_8_and_16_are_refused() {
    for bit_depth in [4, 32] {
        let image = RgbaImage::new(1, 1).unwrap();
        assert!(PixelImage::from_rgba_image(&image, bit_depth).is_err());
    }
}

// Blue holds metallic and green roughness, so the map is RGB = blue and A = max - green, in integers.
#[test]
fn a_gltf_metallic_roughness_png_repacks_to_the_exact_map() {
    for bit_depth in [8, 16] {
        let count = 1usize << bit_depth;
        let max = count - 1;
        let side = if bit_depth == 8 { 16 } else { 256 };
        let mut source = PixelImage::new(side, count / side, PixelLayout::Rgb, bit_depth).unwrap();
        let mut expected =
            PixelImage::new(side, count / side, PixelLayout::Rgba, bit_depth).unwrap();
        for index in 0..count {
            let roughness = max - index;
            let metallic = index;
            put(&mut source, index * 3, index * 5 % count, bit_depth);
            put(&mut source, index * 3 + 1, roughness, bit_depth);
            put(&mut source, index * 3 + 2, metallic, bit_depth);
            for channel in 0..3 {
                put(&mut expected, index * 4 + channel, metallic, bit_depth);
            }
            put(&mut expected, index * 4 + 3, max - roughness, bit_depth);
        }
        let options = png::PngWriteOptions::default();
        let source_png = png::write(&source, &options).unwrap();

        let read = png::read(&source_png).unwrap();
        let map = from_gltf_metallic_roughness(
            &read.pixels.to_rgba_image().unwrap(),
            &GltfMetallicMapOptions::default(),
        )
        .unwrap();
        let map_png = png::write(
            &PixelImage::from_rgba_image(&map, read.info.bit_depth).unwrap(),
            &options,
        )
        .unwrap();

        assert_eq!(
            png::write(&expected, &options).unwrap(),
            map_png,
            "{bit_depth} bits"
        );
    }
}
