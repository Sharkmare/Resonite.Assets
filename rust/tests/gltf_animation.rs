mod common;

use common::read_fixture;
use resonite_assets::animations::animx;
use resonite_assets::animations::{CurveTrack, KeyframeInterpolation};
use resonite_assets::compression::AssetEncoding;
use resonite_assets::conversion::ConversionLoss;
use resonite_assets::error::Error;
use resonite_assets::gltf::to_animation::{
    self, ANIMATION_POINTER_CHANNELS, CHANNELS_WITHOUT_NODE, ROTATION_LINEAR_NLERP,
};
use resonite_assets::gltf::{GltfAnimationConversion, GltfAnimationOptions, GltfFile};
use resonite_assets::json::Json;
use resonite_assets::values::{Float3, FloatQ};

type JsonEdit = fn(&mut Json);

struct Case {
    input: String,
    output: String,
    allow: Vec<String>,
    losses: Vec<ConversionLoss>,
    warnings: usize,
    targets: Vec<String>,
    subdivide_linear_rotations: bool,
    added_rotation_keys: usize,
}

fn text(value: &Json) -> String {
    value.as_str().unwrap().to_owned()
}

fn number(value: &Json) -> usize {
    let Json::Number(digits) = value else {
        panic!("not a number")
    };
    digits.parse().unwrap()
}

fn optional_number(value: &Json) -> Option<usize> {
    match value {
        Json::Null => None,
        other => Some(number(other)),
    }
}

fn cases() -> Vec<Case> {
    let manifest = Json::parse(&read_fixture("gltf/cases.json")).unwrap();
    let Some(Json::Array(cases)) = manifest.get("animations").cloned() else {
        panic!("no animation cases")
    };
    cases
        .iter()
        .map(|case| {
            let Some(Json::Array(allow)) = case.get("allow") else {
                panic!("no allow")
            };
            let Some(Json::Object(losses)) = case.get("losses") else {
                panic!("no losses")
            };
            let Some(Json::Array(targets)) = case.get("targets") else {
                panic!("no targets")
            };
            Case {
                input: text(case.get("input").unwrap()),
                output: text(case.get("output").unwrap()),
                allow: allow.iter().map(text).collect(),
                losses: losses
                    .iter()
                    .map(|(name, count)| ConversionLoss::new(name.clone(), number(count)))
                    .collect(),
                warnings: number(case.get("warnings").unwrap()),
                targets: targets
                    .iter()
                    .map(|target| {
                        format!(
                            "{}|{}|{}|{:?}|{:?}",
                            number(target.get("node").unwrap()),
                            text(target.get("name").unwrap()),
                            text(target.get("path").unwrap()),
                            optional_number(target.get("morph_target").unwrap()),
                            target.get("morph_name").unwrap().as_str(),
                        )
                    })
                    .collect(),
                subdivide_linear_rotations: matches!(
                    case.get("subdivide_linear_rotations"),
                    Some(Json::Bool(true))
                ),
                added_rotation_keys: number(case.get("added_rotation_keys").unwrap()),
            }
        })
        .collect()
}

fn converted(name: &str, allow: Option<&[&str]>) -> Result<GltfAnimationConversion, Error> {
    let case = cases()
        .into_iter()
        .find(|case| case.input == format!("animation_{name}.glb"))
        .unwrap();
    let options = GltfAnimationOptions {
        allowed_losses: allow.map_or_else(
            || case.allow.clone(),
            |names| names.iter().map(|name| (*name).to_owned()).collect(),
        ),
        ..GltfAnimationOptions::default()
    };
    let file = GltfFile::read(&read_fixture(&format!("gltf/animation_{name}.glb")), None).unwrap();
    to_animation::convert(&file, &options)
}

fn curve<T: 'static>(conversion: &GltfAnimationConversion, index: usize) -> &CurveTrack<T> {
    conversion.animation.tracks[index]
        .as_any()
        .downcast_ref::<CurveTrack<T>>()
        .unwrap()
}

#[test]
fn every_case_converts_to_its_animx_with_the_listed_losses_targets_and_warnings() {
    for case in cases() {
        let file = GltfFile::read(&read_fixture(&format!("gltf/{}", case.input)), None).unwrap();
        let options = GltfAnimationOptions {
            allowed_losses: case.allow.clone(),
            subdivide_linear_rotations: case.subdivide_linear_rotations,
            ..GltfAnimationOptions::default()
        };
        let conversion = to_animation::convert(&file, &options).unwrap();

        assert_eq!(
            animx::write(&conversion.animation, AssetEncoding::Plain).unwrap(),
            read_fixture(&format!("gltf/{}", case.output)),
            "{}",
            case.input
        );
        assert_eq!(conversion.losses, case.losses, "{}", case.input);
        assert_eq!(conversion.warnings.len(), case.warnings, "{}", case.input);
        let targets: Vec<String> = conversion
            .targets
            .iter()
            .map(|target| {
                format!(
                    "{}|{}|{}|{:?}|{:?}",
                    target.node_index,
                    target.node_name,
                    target.path.name(),
                    target.morph_target_index,
                    target.morph_target_name.as_deref(),
                )
            })
            .collect();
        assert_eq!(targets, case.targets, "{}", case.input);
        assert_eq!(
            conversion.added_rotation_keys, case.added_rotation_keys,
            "{}",
            case.input
        );
    }
}

#[test]
fn a_step_channel_holds_and_a_cubic_channel_keeps_its_control_points() {
    let conversion = converted("step_and_cubic", None).unwrap();

    let spline = curve::<Float3>(&conversion, 0);
    assert_eq!(
        spline.shared_interpolation,
        KeyframeInterpolation::CUBIC_BEZIER
    );
    let pairs: Vec<_> = spline
        .tangents
        .as_ref()
        .unwrap()
        .iter()
        .map(|pair| (pair.left, pair.right))
        .collect();
    assert_eq!(
        pairs,
        [
            (Float3::new(0.0, 0.0, 0.0), Float3::new(-1.0, 2.0, 3.0)),
            (Float3::new(-1.0, 4.0, 7.0), Float3::new(-3.0, 6.0, 6.0)),
            (Float3::new(-5.0, 0.0, 0.0), Float3::new(-6.0, 0.0, 0.0)),
        ]
    );
    let rotation = curve::<FloatQ>(&conversion, 1);
    let pairs: Vec<_> = rotation
        .tangents
        .as_ref()
        .unwrap()
        .iter()
        .map(|pair| (pair.left, pair.right))
        .collect();
    assert_eq!(
        pairs,
        [
            (
                FloatQ::new(0.0, 0.0, 0.0, 1.0),
                FloatQ::new(3.0, 0.0, 0.0, 1.0)
            ),
            (
                FloatQ::new(1.0, 3.0, 0.0, 0.0),
                FloatQ::new(1.0, 0.0, 0.0, 0.0)
            ),
        ]
    );
    assert_eq!(
        curve::<Float3>(&conversion, 2).shared_interpolation,
        KeyframeInterpolation::HOLD
    );
    assert_eq!(conversion.animation.global_duration, 6.0);
}

#[test]
fn losses_are_counted_and_refused_unless_allowed() {
    let Err(Error::LossRefused(losses)) = converted("lossy", Some(&[])) else {
        panic!("not refused")
    };
    assert_eq!(
        losses,
        [
            ConversionLoss::new(ANIMATION_POINTER_CHANNELS, 1),
            ConversionLoss::new(CHANNELS_WITHOUT_NODE, 1),
            ConversionLoss::new(ROTATION_LINEAR_NLERP, 1),
        ]
    );
}

// The fixture's own binary chunk under a JSON chunk edited by `edit`, as a new glb.
fn glb_with_edited_json(glb: &[u8], edit: impl Fn(&mut Json)) -> Vec<u8> {
    let word = |at: usize| u32::from_le_bytes(glb[at..at + 4].try_into().unwrap()) as usize;
    let json_length = word(12);
    let mut root = Json::parse(&glb[20..20 + json_length]).unwrap();
    edit(&mut root);
    let mut json = root.to_text(false).into_bytes();
    while !json.len().is_multiple_of(4) {
        json.push(b' ');
    }
    let binary = &glb[20 + json_length..];
    let total = 12 + 8 + json.len() + binary.len();
    let mut edited = glb[..8].to_vec();
    edited.extend((total as u32).to_le_bytes());
    edited.extend((json.len() as u32).to_le_bytes());
    edited.extend(&glb[16..20]);
    edited.extend(json);
    edited.extend(binary);
    edited
}

#[test]
fn a_file_with_several_animations_needs_a_choice() {
    let glb = glb_with_edited_json(
        &read_fixture("gltf/animation_transforms_linear.glb"),
        |root| {
            let Some(Json::Array(list)) = root.get("animations").cloned() else {
                panic!("no animations")
            };
            let mut second = list[0].clone();
            second.set("name", Json::string("Second"));
            let mut both = list;
            both.push(second);
            root.set("animations", Json::Array(both));
        },
    );
    let doubled = GltfFile::read(&glb, None).unwrap();

    assert!(matches!(
        to_animation::convert(&doubled, &GltfAnimationOptions::default()),
        Err(Error::InvalidArgument(_))
    ));
    let named = GltfAnimationOptions {
        animation_name: Some("Second".to_owned()),
        ..GltfAnimationOptions::default()
    };
    assert_eq!(
        to_animation::convert(&doubled, &named)
            .unwrap()
            .animation
            .name,
        "Second"
    );
    let first = GltfAnimationOptions {
        animation_index: Some(0),
        ..GltfAnimationOptions::default()
    };
    assert!(
        to_animation::convert(&doubled, &first).unwrap().warnings[0].contains("converted alone")
    );
}

#[test]
fn a_broken_animation_is_refused_as_invalid_data() {
    let broken: [(&str, JsonEdit); 4] = [
        ("unknown interpolation", |root| {
            set_in_animation(root, |animation| {
                animation.set("samplers", broken_sampler(animation));
            })
        }),
        ("unknown path", |root| {
            set_in_animation(root, |animation| {
                let Some(Json::Array(mut channels)) = animation.get("channels").cloned() else {
                    panic!("no channels")
                };
                let mut target = channels[0].get("target").unwrap().clone();
                target.set("path", Json::string("color"));
                channels[0].set("target", target);
                animation.set("channels", Json::Array(channels));
            })
        }),
        ("missing sampler", |root| {
            set_in_animation(root, |animation| {
                let Some(Json::Array(mut channels)) = animation.get("channels").cloned() else {
                    panic!("no channels")
                };
                channels[0].set("sampler", Json::integer(9));
                animation.set("channels", Json::Array(channels));
            })
        }),
        ("no animation", |root| {
            root.set("animations", Json::Array(Vec::new()))
        }),
    ];
    for (name, edit) in broken {
        let glb = glb_with_edited_json(&read_fixture("gltf/animation_transforms_linear.glb"), edit);
        let file = GltfFile::read(&glb, None).unwrap();
        assert!(
            matches!(
                to_animation::convert(&file, &GltfAnimationOptions::default()),
                Err(Error::InvalidData(_))
            ),
            "{name}"
        );
    }
}

fn set_in_animation(root: &mut Json, change: impl Fn(&mut Json)) {
    let Some(Json::Array(mut list)) = root.get("animations").cloned() else {
        panic!("no animations")
    };
    change(&mut list[0]);
    root.set("animations", Json::Array(list));
}

fn broken_sampler(animation: &Json) -> Json {
    let Some(Json::Array(mut samplers)) = animation.get("samplers").cloned() else {
        panic!("no samplers")
    };
    samplers[0].set("interpolation", Json::string("BEZIER"));
    Json::Array(samplers)
}

#[test]
fn the_nlerp_deviation_is_zero_for_equal_rotations_and_grows_with_the_angle() {
    let identity = FloatQ::new(0.0, 0.0, 0.0, 1.0);
    let turned = |degrees: f64| {
        let half = degrees.to_radians() / 2.0;
        FloatQ::new(0.0, half.sin() as f32, 0.0, half.cos() as f32)
    };

    assert!(to_animation::nlerp_deviation_radians(identity, identity).abs() < 1e-12);
    let small = to_animation::nlerp_deviation_radians(identity, turned(10.0));
    let wide = to_animation::nlerp_deviation_radians(identity, turned(120.0));
    assert!(small < 1e-3 && wide > 20.0 * small);
}
