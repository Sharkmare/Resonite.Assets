use resonite_assets::textures::metallic_map::{
    from_gltf_metallic_roughness, GltfMetallicMapOptions,
};
use resonite_assets::textures::RgbaImage;

// Occlusion, roughness, metallic as glTF packs them; the second texel is fully rough and not metal.
fn packed() -> RgbaImage {
    RgbaImage::from_pixels(2, 1, vec![0.3, 0.6, 0.8, 1.0, 0.9, 1.0, 0.0, 1.0]).unwrap()
}

fn mapped(options: GltfMetallicMapOptions) -> Vec<f32> {
    from_gltf_metallic_roughness(&packed(), &options)
        .unwrap()
        .pixels
}

#[test]
fn metallic_goes_to_rgb_and_smoothness_to_alpha() {
    assert_eq!(
        vec![0.8, 0.8, 0.8, 1.0 - 0.6, 0.0, 0.0, 0.0, 0.0],
        mapped(GltfMetallicMapOptions::default())
    );
}

#[test]
fn factors_scale_the_channels_before_smoothness_is_taken() {
    let options = GltfMetallicMapOptions {
        metallic_factor: 0.5,
        roughness_factor: 0.25,
        ..GltfMetallicMapOptions::default()
    };
    let metallic = 0.8f32 * 0.5;
    assert_eq!(
        vec![
            metallic,
            metallic,
            metallic,
            1.0 - 0.6f32 * 0.25,
            0.0,
            0.0,
            0.0,
            1.0 - 0.25
        ],
        mapped(options)
    );
}

#[test]
fn matching_the_import_reads_smoothness_from_red_and_drops_metallic() {
    let options = GltfMetallicMapOptions {
        metallic_factor: 0.5,
        match_import: true,
        ..GltfMetallicMapOptions::default()
    };
    assert_eq!(
        vec![0.0, 0.0, 0.0, 1.0 - 0.3, 0.0, 0.0, 0.0, 1.0 - 0.9],
        mapped(options)
    );
}

#[test]
fn a_factor_outside_zero_to_one_is_refused() {
    for factor in [1.5, -0.1, f32::NAN] {
        let metallic = GltfMetallicMapOptions {
            metallic_factor: factor,
            ..GltfMetallicMapOptions::default()
        };
        let roughness = GltfMetallicMapOptions {
            roughness_factor: factor,
            ..GltfMetallicMapOptions::default()
        };
        assert!(from_gltf_metallic_roughness(&packed(), &metallic).is_err());
        assert!(from_gltf_metallic_roughness(&packed(), &roughness).is_err());
    }
}
