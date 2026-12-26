mod common;

use std::collections::BTreeMap;

use common::{fixture, read_fixture};
use resonite_assets::error::Error;
use resonite_assets::json::Json;
use resonite_assets::textures::dds::{self, DdsImage, DdsStorage, RgbaImage};
use resonite_assets::textures::mip_chain::{
    self, ChainSettings, ColourSpace, EdgeMode, MipFilter, FILTERS,
};

fn text(value: &Json) -> &str {
    value.as_str().unwrap()
}

fn number(value: &Json) -> usize {
    let Json::Number(digits) = value else {
        panic!("not a number")
    };
    digits.parse().unwrap()
}

fn cases() -> Vec<Json> {
    let manifest = Json::parse(&read_fixture("dds/cases.json")).unwrap();
    let Some(Json::Array(cases)) = manifest.get("cases").cloned() else {
        panic!("no cases")
    };
    cases
}

fn settings_of(case: &Json, file: &DdsImage) -> ChainSettings {
    let Some(Json::Object(level_filters)) = case.get("level_filters") else {
        panic!("no level filters")
    };
    let Some(Json::Array(supplied)) = case.get("supplied_levels") else {
        panic!("no supplied levels")
    };
    ChainSettings {
        filter: MipFilter::parse(text(case.get("filter").unwrap())).unwrap(),
        level_filters: level_filters
            .iter()
            .map(|(level, name)| {
                (
                    level.parse().unwrap(),
                    MipFilter::parse(text(name)).unwrap(),
                )
            })
            .collect(),
        edge: if text(case.get("edge").unwrap()) == "wrap" {
            EdgeMode::Wrap
        } else {
            EdgeMode::Clamp
        },
        colour_space: if text(case.get("colour_space").unwrap()) == "srgb" {
            ColourSpace::Srgb
        } else {
            ColourSpace::Linear
        },
        normal_map: matches!(case.get("normal_map"), Some(Json::Bool(true))),
        alpha_cutoff: match case.get("alpha_cutoff") {
            Some(Json::Number(digits)) => Some(digits.parse().unwrap()),
            _ => None,
        },
        supplied_levels: supplied
            .iter()
            .map(|level| (number(level), file.levels[number(level)].clone()))
            .collect(),
    }
}

#[test]
fn each_fixture_is_rebuilt_from_its_level_zero_byte_for_byte() {
    let cases = cases();
    assert!(cases.len() >= 10);
    for case in &cases {
        let name = text(case.get("file").unwrap());
        let bytes = read_fixture(&format!("dds/{name}"));
        let file = dds::decode(&bytes).unwrap();
        assert_eq!(
            file.storage.name(),
            text(case.get("storage").unwrap()),
            "{name}"
        );
        assert_eq!(
            file.levels.len(),
            number(case.get("levels").unwrap()),
            "{name}"
        );

        let rebuilt =
            mip_chain::build_dds(&file.levels[0], &settings_of(case, &file), None).unwrap();

        assert_eq!(rebuilt.storage, file.storage, "{name}");
        assert!(
            dds::encode(rebuilt.storage, &rebuilt.levels).unwrap() == bytes,
            "{name} rebuilt differs"
        );
        assert!(
            dds::encode(file.storage, &file.levels).unwrap() == bytes,
            "{name} rewritten differs"
        );
    }
}

#[test]
fn mip_sizes_follow_the_engine_rule() {
    assert_eq!(
        dds::mip_sizes(100, 60).unwrap(),
        [
            (100, 60),
            (50, 30),
            (25, 15),
            (12, 7),
            (6, 3),
            (3, 1),
            (1, 1)
        ]
    );
    assert_eq!(
        dds::mip_sizes(64, 16).unwrap()[4..],
        [(4, 1), (2, 1), (1, 1)]
    );
    assert_eq!(dds::mip_sizes(1, 1).unwrap(), [(1, 1)]);
}

#[test]
fn a_partial_chain_or_a_wrong_size_is_refused() {
    let mut levels: Vec<RgbaImage> = dds::mip_sizes(8, 8)
        .unwrap()
        .into_iter()
        .map(|(width, height)| RgbaImage::new(width, height).unwrap())
        .collect();
    assert!(matches!(
        dds::encode(DdsStorage::Bgra8, &levels[..2]),
        Err(Error::InvalidArgument(_))
    ));
    levels[2] = RgbaImage::new(2, 3).unwrap();
    assert!(matches!(
        dds::encode(DdsStorage::Bgra8, &levels),
        Err(Error::InvalidArgument(_))
    ));
}

#[test]
fn bgra8_is_stored_blue_first() {
    let level = RgbaImage::from_pixels(
        1,
        1,
        vec![10.0 / 255.0, 20.0 / 255.0, 30.0 / 255.0, 40.0 / 255.0],
    )
    .unwrap();
    let file = dds::encode(DdsStorage::Bgra8, &[level]).unwrap();
    assert_eq!(file[file.len() - 4..], [30, 20, 10, 40]);
}

#[test]
fn the_smallest_exact_storage_is_chosen_and_a_smaller_request_is_refused() {
    let pixel = |values: [f32; 4]| RgbaImage::from_pixels(1, 1, values.to_vec()).unwrap();
    let (eight_bit, halves, floats) = (
        pixel([0.0, 1.0, 128.0 / 255.0, 1.0]),
        pixel([0.5, -2.0, 1000.0, 1.0]),
        pixel([0.1, 0.0, 0.0, 1.0]),
    );
    assert_eq!(
        DdsStorage::choose(&[&eight_bit], None).unwrap(),
        DdsStorage::Bgra8
    );
    assert_eq!(
        DdsStorage::choose(&[&halves], None).unwrap(),
        DdsStorage::Rgba16F
    );
    assert_eq!(
        DdsStorage::choose(&[&eight_bit, &halves], None).unwrap(),
        DdsStorage::Rgba32F
    );
    assert_eq!(
        DdsStorage::choose(&[&floats], None).unwrap(),
        DdsStorage::Rgba32F
    );
    assert_eq!(
        DdsStorage::choose(&[&eight_bit], Some(DdsStorage::Rgba32F)).unwrap(),
        DdsStorage::Rgba32F
    );
    assert!(matches!(
        DdsStorage::choose(&[&halves], Some(DdsStorage::Bgra8)),
        Err(Error::InvalidArgument(_))
    ));
}

// The bits .NET's Half gives: a NaN is made quiet both ways and keeps its sign and top payload bits.
const QUIET_NAN: u32 = 0x7fc0_0000;
const SIGNALLING_NAN: u32 = 0x7f80_2000;
const NEGATIVE_ZERO: u32 = 0x8000_0000;
const WIDENED_HALF_NAN: u32 = 0x7fc0_2000;
const STORED_SIGNALLING_NAN: u16 = 0x7e01;
const SIGNALLING_HALF_NAN: u16 = 0x7c01;
const PAYLOAD_OFFSET: usize = 128;

fn pixel_of_bits(bits: u32) -> RgbaImage {
    RgbaImage::from_pixels(1, 1, vec![f32::from_bits(bits), 0.0, 0.0, 1.0]).unwrap()
}

#[test]
fn a_storage_holds_a_value_only_bit_for_bit() {
    let chosen = |bits: u32| DdsStorage::choose(&[&pixel_of_bits(bits)], None).unwrap();
    assert_eq!(chosen(QUIET_NAN), DdsStorage::Rgba16F);
    assert_eq!(chosen(SIGNALLING_NAN), DdsStorage::Rgba32F);
    assert_eq!(chosen(NEGATIVE_ZERO), DdsStorage::Rgba16F);
    assert_eq!(chosen(0), DdsStorage::Bgra8);
}

#[test]
fn half_nan_keeps_its_payload_and_is_made_quiet() {
    let mut file = dds::encode(DdsStorage::Rgba16F, &[pixel_of_bits(SIGNALLING_NAN)]).unwrap();
    let stored = u16::from_le_bytes([file[PAYLOAD_OFFSET], file[PAYLOAD_OFFSET + 1]]);
    assert_eq!(stored, STORED_SIGNALLING_NAN);
    file[PAYLOAD_OFFSET..PAYLOAD_OFFSET + 2].copy_from_slice(&SIGNALLING_HALF_NAN.to_le_bytes());
    let decoded = dds::decode(&file).unwrap();
    assert_eq!(decoded.levels[0].pixels[0].to_bits(), WIDENED_HALF_NAN);
}

#[test]
fn a_size_whose_payload_overflows_is_refused() {
    let mut file = dds::encode(DdsStorage::Rgba32F, &[RgbaImage::new(1, 1).unwrap()]).unwrap();
    file[12..16].copy_from_slice(&i32::MAX.to_le_bytes());
    file[16..20].copy_from_slice(&i32::MAX.to_le_bytes());
    assert!(matches!(dds::decode(&file), Err(Error::InvalidData(_))));
}

#[test]
fn compressed_and_dx10_layouts_are_refused_as_unsupported() {
    let file = dds::encode(DdsStorage::Rgba32F, &[RgbaImage::new(1, 1).unwrap()]).unwrap();
    for four_cc in [b"DXT1", b"DX10"] {
        let mut changed = file.clone();
        changed[84..88].copy_from_slice(four_cc);
        assert!(matches!(dds::decode(&changed), Err(Error::NotSupported(_))));
    }
    assert!(matches!(
        dds::decode(&file[..100]),
        Err(Error::InvalidData(_))
    ));
    assert!(matches!(
        dds::decode(&file[..file.len() - 1]),
        Err(Error::InvalidData(_))
    ));
}

#[test]
fn each_level_uses_its_own_filter() {
    let source = dds::read_file(fixture("dds/box_srgb.dds"))
        .unwrap()
        .levels
        .remove(0);
    let level_filters = BTreeMap::from([(2, MipFilter::Nearest), (3, MipFilter::Lanczos)]);
    let mixed = mip_chain::build(
        &source,
        &ChainSettings {
            level_filters: level_filters.clone(),
            ..Default::default()
        },
    )
    .unwrap();
    for filter in FILTERS {
        let whole = mip_chain::build(
            &source,
            &ChainSettings {
                filter,
                ..Default::default()
            },
        )
        .unwrap();
        for level in 1..mixed.len() {
            if level_filters.get(&level).copied().unwrap_or(MipFilter::Box) == filter {
                assert!(
                    mixed[level].same_values(&whole[level]),
                    "level {level} is not {filter:?}"
                );
            }
        }
    }
}

#[test]
fn box_is_the_exact_area_average_on_odd_sizes() {
    let mut row = RgbaImage::new(5, 1).unwrap();
    for x in 0..5 {
        row.pixels[x * 4] = (x + 1) as f32;
    }
    let level = mip_chain::resample(&row, 2, 1, MipFilter::Box, EdgeMode::Clamp);
    assert!((level.pixels[0] - (1.0 + 2.0 + 0.5 * 3.0) / 2.5).abs() < 1e-5);
    assert!((level.pixels[4] - (0.5 * 3.0 + 4.0 + 5.0) / 2.5).abs() < 1e-5);
}

#[test]
fn wrap_reaches_across_the_edge_and_clamp_does_not() {
    let mut source = RgbaImage::new(16, 1).unwrap();
    source.pixels[..4].fill(1.0);
    let wrapped = mip_chain::resample(&source, 8, 1, MipFilter::Lanczos, EdgeMode::Wrap);
    let clamped = mip_chain::resample(&source, 8, 1, MipFilter::Lanczos, EdgeMode::Clamp);
    assert!(wrapped.pixels[7 * 4] > clamped.pixels[7 * 4]);
}

#[test]
fn a_bad_supplied_level_or_level_filter_is_refused() {
    let source = RgbaImage::new(16, 16).unwrap();
    let supplied = [
        (2, RgbaImage::new(4, 5).unwrap()),
        (0, source.clone()),
        (9, RgbaImage::new(1, 1).unwrap()),
    ];
    for (level, image) in supplied {
        let settings = ChainSettings {
            supplied_levels: BTreeMap::from([(level, image)]),
            ..Default::default()
        };
        assert!(matches!(
            mip_chain::build(&source, &settings),
            Err(Error::InvalidArgument(_))
        ));
    }
    for level in [0, 5] {
        let settings = ChainSettings {
            level_filters: BTreeMap::from([(level, MipFilter::Nearest)]),
            ..Default::default()
        };
        assert!(matches!(
            mip_chain::build(&source, &settings),
            Err(Error::InvalidArgument(_))
        ));
    }
    let settings = ChainSettings {
        alpha_cutoff: Some(1.0),
        ..Default::default()
    };
    assert!(matches!(
        mip_chain::build(&source, &settings),
        Err(Error::InvalidArgument(_))
    ));
}

#[test]
fn a_value_mip_generation_would_change_is_refused_by_texel_and_channel() {
    use ColourSpace::{Linear, Srgb};
    use MipFilter::{Box as BoxFilter, Lanczos, Mitchell, Nearest};
    let cases = [
        (Srgb, BoxFilter, 0, -4.0, Some("channel R is -4")),
        (
            Srgb,
            BoxFilter,
            2,
            f32::NEG_INFINITY,
            Some("channel B is -infinity"),
        ),
        (
            Linear,
            Lanczos,
            1,
            f32::INFINITY,
            Some("channel G is infinity"),
        ),
        (
            Linear,
            Mitchell,
            3,
            f32::NEG_INFINITY,
            Some("channel A is -infinity"),
        ),
        (Linear, BoxFilter, 0, -4.0, None),
        (Srgb, Nearest, 0, -4.0, None),
        (Linear, BoxFilter, 1, f32::INFINITY, None),
        (Srgb, Lanczos, 0, f32::NAN, None),
    ];
    for (colour_space, filter, channel, value, named) in cases {
        let mut source = RgbaImage::new(4, 4).unwrap();
        source.pixels[5 * 4 + channel] = value;
        let settings = ChainSettings {
            colour_space,
            filter,
            ..Default::default()
        };
        match (mip_chain::build(&source, &settings), named) {
            (Ok(chain), None) => assert_eq!(3, chain.len()),
            (Err(error), Some(named)) => assert!(
                error.to_string().contains(&format!("texel (1, 1) {named}")),
                "{error}"
            ),
            (outcome, _) => panic!("{filter:?} {value}: {:?}", outcome.map(|chain| chain.len())),
        }
    }
}
