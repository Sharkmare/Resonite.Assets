mod common;

use resonite_assets::json::Json;
use resonite_assets::textures::jpeg::{self, JpegColourTransform, UNSUPPORTED};
use resonite_assets::textures::pixel_image::PixelLayout;
use resonite_assets::Error;

// T.83's 1 step of IDCT error grows to 3 through the colour equations (1 + 1.772 for blue).
const GRAY_TOLERANCE: i32 = 1;
const COLOUR_TOLERANCE: i32 = 3;

fn fixture_bytes(name: &str) -> Vec<u8> {
    common::read_fixture(&format!("jpeg/{name}"))
}

fn index_of_marker(file: &[u8], code: u8) -> usize {
    (2..file.len() - 1)
        .find(|&index| file[index] == 0xFF && file[index + 1] == code)
        .unwrap_or_else(|| panic!("No marker {code:02X}."))
}

fn with_frame_marker(name: &str, sof_code: u8) -> Vec<u8> {
    let mut file = fixture_bytes(name);
    let frame = index_of_marker(&file, 0xC0);
    file[frame + 1] = sof_code;
    file
}

fn invalid_data_message(file: &[u8]) -> String {
    match jpeg::read(file) {
        Err(Error::InvalidData(message)) => message,
        other => panic!("expected invalid data, got {other:?}"),
    }
}

#[test]
fn each_fixture_decodes_within_the_idct_tolerance_of_libjpeg_turbo() {
    let cases = common::fixture_cases("jpeg");
    assert!(cases.len() > 10);
    for case in &cases {
        let name = common::case_text(case, "file");
        let image = jpeg::read(&fixture_bytes(name)).unwrap();
        let expected = fixture_bytes(common::case_text(case, "expected"));
        let components = common::case_number(case, "components");
        let pixels = &image.pixels;
        assert_eq!(
            common::case_number(case, "width") as usize,
            pixels.width,
            "{name}"
        );
        assert_eq!(
            common::case_number(case, "height") as usize,
            pixels.height,
            "{name}"
        );
        let layout = if components == 1 {
            PixelLayout::Gray
        } else {
            PixelLayout::Rgb
        };
        assert_eq!(layout, pixels.layout, "{name}");
        assert_eq!(expected.len(), pixels.samples.len(), "{name}");

        let tolerance = if components == 1 {
            GRAY_TOLERANCE
        } else {
            COLOUR_TOLERANCE
        };
        let mut largest = 0;
        let mut differing = 0;
        for (want, got) in expected.iter().zip(&pixels.samples) {
            let gap = (*want as i32 - *got as i32).abs();
            largest = largest.max(gap);
            if gap != 0 {
                differing += 1;
            }
        }
        assert!(
            largest <= tolerance,
            "{name}: largest difference {largest}, {differing} of {} samples differ",
            expected.len()
        );
        assert!(
            differing * 4 < expected.len(),
            "{name}: {differing} of {} samples differ",
            expected.len()
        );

        assert_eq!(
            common::case_flag(case, "progressive"),
            image.info.progressive,
            "{name}"
        );
        assert_eq!(
            common::case_flag(case, "restarts"),
            image.info.restart_interval > 0,
            "{name}"
        );
        let orientation = match case.get("orientation") {
            Some(Json::Number(text)) => Some(text.parse::<u16>().unwrap()),
            _ => None,
        };
        assert_eq!(orientation, image.info.orientation, "{name}");
        let transform = if components == 1 {
            JpegColourTransform::None
        } else if common::case_flag(case, "rgb") {
            JpegColourTransform::Rgb
        } else {
            JpegColourTransform::YCbCr
        };
        assert_eq!(transform, image.info.colour_transform, "{name}");
    }
}

#[test]
fn sampling_is_reported_per_component() {
    for (name, sampling) in [
        ("colour_420.jpg", "2x2,1x1,1x1"),
        ("colour_422.jpg", "2x1,1x1,1x1"),
        ("colour_444.jpg", "1x1,1x1,1x1"),
    ] {
        assert_eq!(
            sampling,
            jpeg::read(&fixture_bytes(name)).unwrap().info.sampling
        );
    }
}

#[test]
fn a_coding_this_reader_does_not_decode_is_refused_by_name() {
    for (sof_code, name) in [
        (0xC9u8, "arithmetic coding"),
        (0xCA, "arithmetic coding"),
        (0xC3, "lossless JPEG"),
        (0xC5, "hierarchical JPEG"),
    ] {
        match jpeg::read(&with_frame_marker("colour_420.jpg", sof_code)) {
            Err(Error::NotSupported(message)) => {
                assert!(message.contains(name), "{sof_code:02X}: {message}")
            }
            other => panic!("{sof_code:02X}: expected not supported, got {other:?}"),
        }
    }
}

#[test]
fn twelve_bit_samples_are_refused_by_name() {
    let mut file = fixture_bytes("gray_baseline.jpg");
    let frame = index_of_marker(&file, 0xC0);
    file[frame + 4] = 12;
    match jpeg::read(&file) {
        Err(Error::NotSupported(message)) => assert!(message.contains("12-bit"), "{message}"),
        other => panic!("expected not supported, got {other:?}"),
    }
}

#[test]
fn the_list_of_what_is_refused_names_each_refusal() {
    for name in [
        "arithmetic coding",
        "12-bit",
        "lossless JPEG",
        "hierarchical JPEG",
        "CMYK",
    ] {
        assert!(
            UNSUPPORTED.iter().any(|entry| entry.contains(name)),
            "{name}"
        );
    }
}

#[test]
fn a_file_cut_inside_its_scan_is_refused() {
    let file = fixture_bytes("colour_420.jpg");
    let scan = index_of_marker(&file, 0xDA);
    let cut = &file[..scan + (file.len() - scan) / 2];
    assert!(matches!(jpeg::read(cut), Err(Error::InvalidData(_))));
}

#[test]
fn a_restart_marker_out_of_sequence_is_refused() {
    let mut file = fixture_bytes("colour_420_restarts.jpg");
    let restart = index_of_marker(&file, 0xD0);
    file[restart + 1] = 0xD3;
    let message = invalid_data_message(&file);
    assert!(message.contains("restart marker D0"), "{message}");
}

#[test]
fn a_missing_huffman_table_is_refused() {
    let mut file = fixture_bytes("gray_baseline.jpg");
    let table = index_of_marker(&file, 0xC4);
    file[table + 1] = 0xFE;
    assert!(matches!(jpeg::read(&file), Err(Error::InvalidData(_))));
}

// Values within 0.01 of a half are skipped, as the 16-bit fixed point may round them either way.
#[test]
fn ycbcr_converts_by_the_jfif_equations() {
    let mut checked_samples = 0u64;
    for luma in 0..256u32 {
        for blue in 0..256u32 {
            for red in 0..256u32 {
                let rgb = jpeg::ycbcr_to_rgb(luma as u8, blue as u8, red as u8);
                let (luma_value, blue_offset, red_offset) =
                    (luma as f64, blue as f64 - 128.0, red as f64 - 128.0);
                let exact = [
                    luma_value + 1.402 * red_offset,
                    luma_value - 0.344136 * blue_offset - 0.714136 * red_offset,
                    luma_value + 1.772 * blue_offset,
                ];
                for channel in 0..3 {
                    let fraction = exact[channel] - exact[channel].floor();
                    if (fraction - 0.5).abs() < 0.01 {
                        continue;
                    }
                    let expected = (exact[channel] + 0.5).floor().clamp(0.0, 255.0) as u8;
                    assert!(
                        expected == rgb[channel],
                        "Y {luma} Cb {blue} Cr {red} channel {channel}: {}, JFIF gives {expected}",
                        rgb[channel]
                    );
                    checked_samples += 1;
                }
            }
        }
    }
    assert!(
        checked_samples > 49_000_000,
        "only {checked_samples} samples were away from a tie"
    );
}

struct Lcg(u64);

impl Lcg {
    fn next_below(&mut self, bound: u64) -> u64 {
        self.0 = self
            .0
            .wrapping_mul(6364136223846793005)
            .wrapping_add(1442695040888963407);
        (self.0 >> 33) % bound
    }

    fn next_in(&mut self, low: i64, high: i64) -> i64 {
        low + self.next_below((high - low + 1) as u64) as i64
    }
}

// IEEE 1180-1990, the accuracy test T.83 points to.
#[test]
fn the_inverse_dct_meets_ieee_1180_accuracy() {
    const BLOCKS: usize = 10000;
    for (low, high, sign) in [(-128i64, 127i64, 1i64), (-5, 5, 2), (-128, 127, -3)] {
        let mut random = Lcg((1180 + low * sign) as u64);
        let mut basis = [[0f64; 8]; 8];
        for (frequency, row) in basis.iter_mut().enumerate() {
            for (position, slot) in row.iter_mut().enumerate() {
                *slot = (if frequency == 0 { 0.125f64.sqrt() } else { 0.5 })
                    * ((2 * position + 1) as f64 * frequency as f64 * std::f64::consts::PI / 16.0)
                        .cos();
            }
        }
        let mut squared_error = [0f64; 64];
        let mut signed_error = [0f64; 64];
        let mut peak = 0i32;
        let unit_quant = [1u16; 64];
        let mut ours = [0u8; 64];
        for _ in 0..BLOCKS {
            let mut samples = [0f64; 64];
            for sample in samples.iter_mut() {
                *sample = (sign * random.next_in(low, high)) as f64;
            }
            let mut coefficients = [0i16; 64];
            for v in 0..8 {
                for u in 0..8 {
                    let mut sum = 0f64;
                    for y in 0..8 {
                        for x in 0..8 {
                            sum += samples[y * 8 + x] * basis[v][y] * basis[u][x];
                        }
                    }
                    coefficients[v * 8 + u] = sum.round().clamp(-2048.0, 2047.0) as i16;
                }
            }
            jpeg::transform_block(&coefficients, &unit_quant, &mut ours, 8);
            for y in 0..8 {
                for x in 0..8 {
                    let mut sum = 0f64;
                    for v in 0..8 {
                        for u in 0..8 {
                            sum += coefficients[v * 8 + u] as f64 * basis[v][y] * basis[u][x];
                        }
                    }
                    let reference = (sum + 128.0).round().clamp(0.0, 255.0) as i32;
                    let error = ours[y * 8 + x] as i32 - reference;
                    peak = peak.max(error.abs());
                    squared_error[y * 8 + x] += (error * error) as f64;
                    signed_error[y * 8 + x] += error as f64;
                }
            }
        }
        let blocks = BLOCKS as f64;
        let worst_squared = squared_error.iter().cloned().fold(0.0, f64::max) / blocks;
        let worst_signed = signed_error
            .iter()
            .map(|value| value.abs())
            .fold(0.0, f64::max)
            / blocks;
        let label = format!("range {low}..{high} sign {sign}");
        assert!(peak <= 1, "{label}: peak error {peak}");
        assert!(
            worst_squared <= 0.06,
            "{label}: worst position mean square error {worst_squared}"
        );
        let overall_squared = squared_error.iter().sum::<f64>() / blocks / 64.0;
        assert!(
            overall_squared <= 0.02,
            "{label}: overall mean square error {overall_squared}"
        );
        assert!(
            worst_signed <= 0.015,
            "{label}: worst position mean error {worst_signed}"
        );
        let overall_signed = signed_error.iter().sum::<f64>().abs() / blocks / 64.0;
        assert!(
            overall_signed <= 0.0015,
            "{label}: overall mean error {overall_signed}"
        );
    }
}
