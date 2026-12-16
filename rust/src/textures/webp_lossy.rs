use super::pixel_image::{PixelImage, PixelLayout};
use super::webp_tables::{
    AC_QUANTIZER_STEPS, COEFFICIENT_BANDS, COEFFICIENT_UPDATE_PROBABILITIES, DC_QUANTIZER_STEPS,
    DEFAULT_COEFFICIENT_PROBABILITIES, EXTRA_BIT_BASE, EXTRA_BIT_PROBABILITIES,
    KEYFRAME_CHROMA_MODE_PROBABILITIES, KEYFRAME_CHROMA_MODE_TREE,
    KEYFRAME_LUMA_MODE_PROBABILITIES, KEYFRAME_LUMA_MODE_TREE,
    KEYFRAME_SUBBLOCK_MODE_PROBABILITIES, KEYFRAME_SUBBLOCK_MODE_TREE, SEGMENT_TREE, TOKEN_TREE,
    ZIGZAG_ORDER,
};
use crate::error::{invalid_data, Result};

const KEY_FRAME_HEADER_BYTES: usize = 10;
const MACROBLOCK_SIZE: usize = 16;
const SEGMENT_COUNT: usize = 4;
const COEFFICIENT_BAND_COUNT: usize = 8;
const CONTEXT_COUNT: usize = 3;
const TOKEN_PROBABILITY_COUNT: usize = 11;
const SUBBLOCK_MODE_COUNT: usize = 10;
const SUBBLOCK_PROBABILITY_COUNT: usize = 9;
const EXTRA_BIT_ROW_STRIDE: usize = 12;
const OVERREAD_LIMIT: usize = 4;
const PROBABILITY_HALF: u8 = 128;
const MAX_QUANTIZER_INDEX: i32 = 127;
const MAX_CHROMA_DC_QUANTIZER_INDEX: i32 = 117;
const Y2_AC_SCALE: i32 = 101581;
const Y2_AC_MINIMUM: i32 = 8;
const BLOCK_TYPE_LUMA_AFTER_Y2: usize = 0;
const BLOCK_TYPE_Y2: usize = 1;
const BLOCK_TYPE_CHROMA: usize = 2;
const BLOCK_TYPE_LUMA_WITH_DC: usize = 3;
const LUMA_VERTICAL_PREDICTION: usize = 1;
const LUMA_HORIZONTAL_PREDICTION: usize = 2;
const LUMA_TRUE_MOTION_PREDICTION: usize = 3;
const LUMA_SUBBLOCK_PREDICTION: usize = 4;
const WORK_BYTES_PER_ROW: usize = 32;
const CHROMA_WORK_BYTES_PER_ROW: usize = 16;
const LUMA_COEFFICIENT_OFFSET: usize = 0;
const BLUE_COEFFICIENT_OFFSET: usize = 256;
const RED_COEFFICIENT_OFFSET: usize = 320;
const ABOVE_EDGE_VALUE: u8 = 127;
const LEFT_EDGE_VALUE: u8 = 129;
const DC_TRANSFORM_ROUND: i32 = 4;
const TRANSFORM_SCALE_ONE: i32 = 20091;
const TRANSFORM_SCALE_TWO: i32 = 35468;
const COLOUR_FIX_BITS: i32 = 6;
const COLOUR_OVERFLOW_MASK: i32 = (256 << COLOUR_FIX_BITS) - 1;

struct BoolDecoder<'a> {
    data: &'a [u8],
    end: usize,
    position: usize,
    value: u32,
    range: i32,
    bit_count: i32,
}

impl<'a> BoolDecoder<'a> {
    fn new(data: &'a [u8], start: usize, end: usize) -> Result<BoolDecoder<'a>> {
        let mut decoder = BoolDecoder {
            data,
            end,
            position: start,
            value: 0,
            range: 255,
            bit_count: 0,
        };
        decoder.value = (decoder.next_byte()? as u32) << 8;
        decoder.value |= decoder.next_byte()? as u32;
        Ok(decoder)
    }

    fn next_byte(&mut self) -> Result<u8> {
        if self.position < self.end {
            self.position += 1;
            return Ok(self.data[self.position - 1]);
        }
        self.position += 1;
        if self.position > self.end + OVERREAD_LIMIT {
            return Err(invalid_data("A lossy WebP partition ends early."));
        }
        Ok(0)
    }

    fn read_bool(&mut self, probability: u8) -> Result<i32> {
        let split = 1 + (((self.range - 1) * probability as i32) >> 8);
        let split_value = (split as u32) << 8;
        let bit;
        if self.value >= split_value {
            bit = 1;
            self.range -= split;
            self.value -= split_value;
        } else {
            bit = 0;
            self.range = split;
        }
        while self.range < 128 {
            self.value <<= 1;
            self.range <<= 1;
            self.bit_count += 1;
            if self.bit_count == 8 {
                self.bit_count = 0;
                self.value |= self.next_byte()? as u32;
            }
        }
        Ok(bit)
    }

    fn read_flag(&mut self) -> Result<bool> {
        Ok(self.read_bool(PROBABILITY_HALF)? == 1)
    }

    fn read_literal(&mut self, bits: usize) -> Result<i32> {
        let mut result = 0;
        for _ in 0..bits {
            result = result << 1 | self.read_bool(PROBABILITY_HALF)?;
        }
        Ok(result)
    }

    fn read_signed(&mut self, bits: usize) -> Result<i32> {
        let magnitude = self.read_literal(bits)?;
        Ok(if self.read_flag()? {
            -magnitude
        } else {
            magnitude
        })
    }

    fn read_optional_signed(&mut self, bits: usize) -> Result<i32> {
        if self.read_flag()? {
            self.read_signed(bits)
        } else {
            Ok(0)
        }
    }

    fn read_tree(
        &mut self,
        tree: &[i8],
        probabilities: &[u8],
        probability_start: usize,
        start_node: usize,
    ) -> Result<usize> {
        let mut node = start_node as i32;
        loop {
            let bit = self.read_bool(probabilities[probability_start + (node as usize >> 1)])?;
            node = tree[(node + bit) as usize] as i32;
            if node <= 0 {
                break;
            }
        }
        Ok((-node) as usize)
    }
}

#[derive(Default)]
struct SegmentQuantizers {
    luma_dc: [i32; SEGMENT_COUNT],
    luma_ac: [i32; SEGMENT_COUNT],
    y2_dc: [i32; SEGMENT_COUNT],
    y2_ac: [i32; SEGMENT_COUNT],
    chroma_dc: [i32; SEGMENT_COUNT],
    chroma_ac: [i32; SEGMENT_COUNT],
}

struct LossyHeader {
    segmentation_enabled: bool,
    update_segment_map: bool,
    absolute_segment_values: bool,
    simple_filter: bool,
    filter_adjustments: bool,
    use_skip_probability: bool,
    segment_quantizer: [i32; SEGMENT_COUNT],
    segment_filter_level: [i32; SEGMENT_COUNT],
    segment_probabilities: [u8; 3],
    reference_filter_delta: [i32; 4],
    mode_filter_delta: [i32; 4],
    filter_level: i32,
    sharpness: i32,
    partition_count: usize,
    skip_probability: u8,
    base_quantizer: i32,
    luma_dc_delta: i32,
    y2_dc_delta: i32,
    y2_ac_delta: i32,
    chroma_dc_delta: i32,
    chroma_ac_delta: i32,
    coefficient_probabilities: Vec<u8>,
}

fn divide_up(value: usize, divisor: usize) -> usize {
    value.div_ceil(divisor)
}

fn read_uint24(bytes: &[u8]) -> usize {
    bytes[0] as usize | (bytes[1] as usize) << 8 | (bytes[2] as usize) << 16
}

// Decodes one VP8 key frame, the ALPH plane coming from the closure once the size is known.
pub fn decode_lossy(
    file: &[u8],
    start: usize,
    length: usize,
    alpha_plane: Option<&dyn Fn(usize, usize) -> Result<Vec<u8>>>,
) -> Result<PixelImage> {
    if length < KEY_FRAME_HEADER_BYTES {
        return Err(invalid_data(format!(
            "The VP8 chunk holds {length} bytes, not even its {KEY_FRAME_HEADER_BYTES} byte header."
        )));
    }
    let tag =
        file[start] as usize | (file[start + 1] as usize) << 8 | (file[start + 2] as usize) << 16;
    if tag & 1 != 0 {
        return Err(invalid_data("The VP8 frame is not a key frame."));
    }
    let version = (tag >> 1) & 7;
    if version > 3 {
        return Err(invalid_data(format!(
            "The VP8 profile is {version}, not 0 to 3."
        )));
    }
    let first_partition_size = tag >> 5;
    if file[start + 3] != 0x9D || file[start + 4] != 0x01 || file[start + 5] != 0x2A {
        return Err(invalid_data("The VP8 frame lacks its 9D 01 2A start code."));
    }
    let width = (u16::from_le_bytes([file[start + 6], file[start + 7]]) & 0x3FFF) as usize;
    let height = (u16::from_le_bytes([file[start + 8], file[start + 9]]) & 0x3FFF) as usize;
    if width == 0 || height == 0 {
        return Err(invalid_data(format!("The VP8 frame is {width}x{height}.")));
    }
    let first_partition_start = start + KEY_FRAME_HEADER_BYTES;
    let end = start + length;
    if first_partition_start + first_partition_size > end {
        return Err(invalid_data(format!(
            "The VP8 first partition of {first_partition_size} bytes runs past the chunk."
        )));
    }

    let mut bits = BoolDecoder::new(
        file,
        first_partition_start,
        first_partition_start + first_partition_size,
    )?;
    let header = read_lossy_header(&mut bits)?;
    let mut token_partitions = open_token_partitions(
        file,
        first_partition_start + first_partition_size,
        end,
        header.partition_count,
    )?;

    let macroblocks_wide = divide_up(width, MACROBLOCK_SIZE);
    let macroblocks_high = divide_up(height, MACROBLOCK_SIZE);
    let mut frame = LossyFrame::new(width, height, macroblocks_wide, macroblocks_high);
    decode_macroblocks(&mut bits, &mut token_partitions, &header, &mut frame)?;
    if header.filter_level != 0 {
        apply_loop_filter(&mut frame, &header);
    }

    let plane = match alpha_plane {
        Some(decode) => Some(decode(width, height)?),
        None => None,
    };
    yuv_to_image(&frame, plane.as_deref())
}

fn read_lossy_header(bits: &mut BoolDecoder) -> Result<LossyHeader> {
    let mut header = LossyHeader {
        segmentation_enabled: false,
        update_segment_map: false,
        absolute_segment_values: false,
        simple_filter: false,
        filter_adjustments: false,
        use_skip_probability: false,
        segment_quantizer: [0; SEGMENT_COUNT],
        segment_filter_level: [0; SEGMENT_COUNT],
        segment_probabilities: [255; 3],
        reference_filter_delta: [0; 4],
        mode_filter_delta: [0; 4],
        filter_level: 0,
        sharpness: 0,
        partition_count: 1,
        skip_probability: 0,
        base_quantizer: 0,
        luma_dc_delta: 0,
        y2_dc_delta: 0,
        y2_ac_delta: 0,
        chroma_dc_delta: 0,
        chroma_ac_delta: 0,
        coefficient_probabilities: Vec::new(),
    };
    bits.read_flag()?;
    bits.read_flag()?;
    header.segmentation_enabled = bits.read_flag()?;
    if header.segmentation_enabled {
        header.update_segment_map = bits.read_flag()?;
        let update_data = bits.read_flag()?;
        if update_data {
            header.absolute_segment_values = bits.read_flag()?;
            for slot in header.segment_quantizer.iter_mut() {
                *slot = bits.read_optional_signed(7)?;
            }
            for slot in header.segment_filter_level.iter_mut() {
                *slot = bits.read_optional_signed(6)?;
            }
        }
        if header.update_segment_map {
            for slot in header.segment_probabilities.iter_mut() {
                *slot = if bits.read_flag()? {
                    bits.read_literal(8)? as u8
                } else {
                    255
                };
            }
        }
    }
    header.simple_filter = bits.read_flag()?;
    header.filter_level = bits.read_literal(6)?;
    header.sharpness = bits.read_literal(3)?;
    header.filter_adjustments = bits.read_flag()?;
    if header.filter_adjustments && bits.read_flag()? {
        for slot in header.reference_filter_delta.iter_mut() {
            if bits.read_flag()? {
                *slot = bits.read_signed(6)?;
            }
        }
        for slot in header.mode_filter_delta.iter_mut() {
            if bits.read_flag()? {
                *slot = bits.read_signed(6)?;
            }
        }
    }
    header.partition_count = 1 << bits.read_literal(2)?;
    header.base_quantizer = bits.read_literal(7)?;
    header.luma_dc_delta = bits.read_optional_signed(4)?;
    header.y2_dc_delta = bits.read_optional_signed(4)?;
    header.y2_ac_delta = bits.read_optional_signed(4)?;
    header.chroma_dc_delta = bits.read_optional_signed(4)?;
    header.chroma_ac_delta = bits.read_optional_signed(4)?;
    bits.read_flag()?;
    header.coefficient_probabilities = DEFAULT_COEFFICIENT_PROBABILITIES.to_vec();
    for index in 0..COEFFICIENT_UPDATE_PROBABILITIES.len() {
        if bits.read_bool(COEFFICIENT_UPDATE_PROBABILITIES[index])? == 1 {
            header.coefficient_probabilities[index] = bits.read_literal(8)? as u8;
        }
    }
    header.use_skip_probability = bits.read_flag()?;
    if header.use_skip_probability {
        header.skip_probability = bits.read_literal(8)? as u8;
    }
    Ok(header)
}

fn open_token_partitions(
    file: &[u8],
    start: usize,
    end: usize,
    count: usize,
) -> Result<Vec<BoolDecoder<'_>>> {
    let size_table_bytes = 3 * (count - 1);
    if start + size_table_bytes > end {
        return Err(invalid_data(
            "The VP8 chunk ends inside its partition size table.",
        ));
    }
    let mut partitions = Vec::with_capacity(count);
    let mut position = start + size_table_bytes;
    for index in 0..count {
        let size = if index < count - 1 {
            read_uint24(&file[start + 3 * index..])
        } else {
            end - position
        };
        if position + size > end {
            return Err(invalid_data(format!(
                "VP8 partition {index} of {size} bytes runs past the chunk."
            )));
        }
        partitions.push(BoolDecoder::new(file, position, position + size)?);
        position += size;
    }
    Ok(partitions)
}

fn build_quantizers(header: &LossyHeader) -> SegmentQuantizers {
    let mut quantizers = SegmentQuantizers::default();
    let dc_step = |index: i32| DC_QUANTIZER_STEPS[index as usize] as i32;
    let ac_step = |index: i32| AC_QUANTIZER_STEPS[index as usize] as i32;
    for segment in 0..SEGMENT_COUNT {
        let mut index = header.base_quantizer;
        if header.segmentation_enabled {
            index = if header.absolute_segment_values {
                header.segment_quantizer[segment]
            } else {
                index + header.segment_quantizer[segment]
            };
        }
        let limited = |value: i32| value.clamp(0, MAX_QUANTIZER_INDEX);
        quantizers.luma_dc[segment] = dc_step(limited(index + header.luma_dc_delta));
        quantizers.luma_ac[segment] = ac_step(limited(index));
        quantizers.y2_dc[segment] = dc_step(limited(index + header.y2_dc_delta)) * 2;
        quantizers.y2_ac[segment] =
            ((ac_step(limited(index + header.y2_ac_delta)) * Y2_AC_SCALE) >> 16).max(Y2_AC_MINIMUM);
        quantizers.chroma_dc[segment] =
            dc_step((index + header.chroma_dc_delta).clamp(0, MAX_CHROMA_DC_QUANTIZER_INDEX));
        quantizers.chroma_ac[segment] = ac_step(limited(index + header.chroma_ac_delta));
    }
    quantizers
}

#[derive(Clone, Copy, Default)]
struct MacroblockFilter {
    limit: i32,
    interior_limit: i32,
    high_variance_threshold: i32,
    inner: bool,
}

struct LossyFrame {
    width: usize,
    height: usize,
    macroblocks_wide: usize,
    macroblocks_high: usize,
    luma_stride: usize,
    chroma_stride: usize,
    luma: Vec<u8>,
    chroma_blue: Vec<u8>,
    chroma_red: Vec<u8>,
    filters: Vec<MacroblockFilter>,
}

impl LossyFrame {
    fn new(width: usize, height: usize, macroblocks_wide: usize, macroblocks_high: usize) -> Self {
        LossyFrame {
            width,
            height,
            macroblocks_wide,
            macroblocks_high,
            luma_stride: macroblocks_wide * MACROBLOCK_SIZE,
            chroma_stride: macroblocks_wide * 8,
            luma: vec![0; macroblocks_wide * MACROBLOCK_SIZE * macroblocks_high * MACROBLOCK_SIZE],
            chroma_blue: vec![0; macroblocks_wide * 8 * macroblocks_high * 8],
            chroma_red: vec![0; macroblocks_wide * 8 * macroblocks_high * 8],
            filters: vec![MacroblockFilter::default(); macroblocks_wide * macroblocks_high],
        }
    }
}

fn filter_level_for(header: &LossyHeader, segment: usize, subblock_prediction: bool) -> i32 {
    let mut level = header.filter_level;
    if header.segmentation_enabled {
        level = header.segment_filter_level[segment];
        if !header.absolute_segment_values {
            level += header.filter_level;
        }
    }
    if header.filter_adjustments {
        level += header.reference_filter_delta[0];
        if subblock_prediction {
            level += header.mode_filter_delta[0];
        }
    }
    level.clamp(0, 63)
}

fn filter_strength(
    header: &LossyHeader,
    segment: usize,
    subblock_prediction: bool,
) -> MacroblockFilter {
    let level = filter_level_for(header, segment, subblock_prediction);
    let mut strength = MacroblockFilter {
        inner: subblock_prediction,
        ..MacroblockFilter::default()
    };
    if level == 0 {
        return strength;
    }
    let mut interior = level;
    if header.sharpness > 0 {
        interior >>= if header.sharpness > 4 { 2 } else { 1 };
        if interior > 9 - header.sharpness {
            interior = 9 - header.sharpness;
        }
    }
    if interior < 1 {
        interior = 1;
    }
    strength.interior_limit = interior;
    strength.limit = 2 * level + interior;
    strength.high_variance_threshold = if level >= 40 {
        2
    } else if level >= 15 {
        1
    } else {
        0
    };
    strength
}

struct MacroblockState {
    coefficients: [i32; 16 * 24],
    block_codes: [i32; 24],
    subblock_modes: [usize; 16],
    segment_id: usize,
    luma_mode: usize,
    chroma_mode: usize,
    skip: bool,
}

struct ContextRow {
    above_non_zero: Vec<u8>,
    left_non_zero: [u8; 9],
    above_modes: Vec<usize>,
    left_modes: [usize; 4],
}

fn decode_macroblocks(
    bits: &mut BoolDecoder,
    token_partitions: &mut [BoolDecoder],
    header: &LossyHeader,
    frame: &mut LossyFrame,
) -> Result<()> {
    let quantizers = build_quantizers(header);
    let mut contexts = ContextRow {
        above_non_zero: vec![0; frame.macroblocks_wide * 9],
        left_non_zero: [0; 9],
        above_modes: vec![0; frame.macroblocks_wide * 4],
        left_modes: [0; 4],
    };
    let mut macroblock = MacroblockState {
        coefficients: [0; 16 * 24],
        block_codes: [0; 24],
        subblock_modes: [0; 16],
        segment_id: 0,
        luma_mode: 0,
        chroma_mode: 0,
        skip: false,
    };
    let mut luma_work = vec![0u8; WORK_BYTES_PER_ROW * 17];
    let mut blue_work = vec![0u8; CHROMA_WORK_BYTES_PER_ROW * 9];
    let mut red_work = vec![0u8; CHROMA_WORK_BYTES_PER_ROW * 9];
    let mut strengths = [[MacroblockFilter::default(); 2]; SEGMENT_COUNT];
    for (segment, pair) in strengths.iter_mut().enumerate() {
        pair[0] = filter_strength(header, segment, false);
        pair[1] = filter_strength(header, segment, true);
    }
    let partition_count = token_partitions.len();
    for row in 0..frame.macroblocks_high {
        let tokens = &mut token_partitions[row % partition_count];
        contexts.left_non_zero = [0; 9];
        contexts.left_modes = [0; 4];
        for column in 0..frame.macroblocks_wide {
            read_macroblock_modes(bits, header, &mut contexts, &mut macroblock, column)?;
            let mut has_coefficients = false;
            if !macroblock.skip {
                has_coefficients = read_residuals(
                    tokens,
                    header,
                    &quantizers,
                    &mut contexts,
                    &mut macroblock,
                    column,
                )?;
            } else {
                clear_residual_contexts(&mut contexts, &mut macroblock, column);
            }
            reconstruct(
                frame,
                &macroblock,
                &mut luma_work,
                &mut blue_work,
                &mut red_work,
                column,
                row,
            );
            let subblocks = macroblock.luma_mode == LUMA_SUBBLOCK_PREDICTION;
            let mut strength = strengths[macroblock.segment_id][subblocks as usize];
            strength.inner |= has_coefficients;
            frame.filters[row * frame.macroblocks_wide + column] = strength;
        }
    }
    Ok(())
}

fn implied_subblock_mode(luma_mode: usize) -> usize {
    match luma_mode {
        LUMA_VERTICAL_PREDICTION => 2,
        LUMA_HORIZONTAL_PREDICTION => 3,
        LUMA_TRUE_MOTION_PREDICTION => 1,
        _ => 0,
    }
}

fn read_macroblock_modes(
    bits: &mut BoolDecoder,
    header: &LossyHeader,
    contexts: &mut ContextRow,
    macroblock: &mut MacroblockState,
    column: usize,
) -> Result<()> {
    macroblock.segment_id = if header.update_segment_map {
        bits.read_tree(&SEGMENT_TREE, &header.segment_probabilities, 0, 0)?
    } else {
        0
    };
    macroblock.skip = header.use_skip_probability && bits.read_bool(header.skip_probability)? == 1;
    macroblock.luma_mode = bits.read_tree(
        &KEYFRAME_LUMA_MODE_TREE,
        &KEYFRAME_LUMA_MODE_PROBABILITIES,
        0,
        0,
    )?;
    if macroblock.luma_mode == LUMA_SUBBLOCK_PREDICTION {
        for index in 0..16 {
            let above = if index < 4 {
                contexts.above_modes[column * 4 + index]
            } else {
                macroblock.subblock_modes[index - 4]
            };
            let left = if index & 3 == 0 {
                contexts.left_modes[index >> 2]
            } else {
                macroblock.subblock_modes[index - 1]
            };
            let mode = bits.read_tree(
                &KEYFRAME_SUBBLOCK_MODE_TREE,
                &KEYFRAME_SUBBLOCK_MODE_PROBABILITIES,
                (above * SUBBLOCK_MODE_COUNT + left) * SUBBLOCK_PROBABILITY_COUNT,
                0,
            )?;
            macroblock.subblock_modes[index] = mode;
        }
    } else {
        macroblock.subblock_modes = [implied_subblock_mode(macroblock.luma_mode); 16];
    }
    for index in 0..4 {
        contexts.above_modes[column * 4 + index] = macroblock.subblock_modes[12 + index];
        contexts.left_modes[index] = macroblock.subblock_modes[index * 4 + 3];
    }
    macroblock.chroma_mode = bits.read_tree(
        &KEYFRAME_CHROMA_MODE_TREE,
        &KEYFRAME_CHROMA_MODE_PROBABILITIES,
        0,
        0,
    )?;
    Ok(())
}

fn clear_residual_contexts(
    contexts: &mut ContextRow,
    macroblock: &mut MacroblockState,
    column: usize,
) {
    let above = column * 9;
    macroblock.coefficients = [0; 16 * 24];
    macroblock.block_codes = [0; 24];
    for index in 0..8 {
        contexts.above_non_zero[above + index] = 0;
        contexts.left_non_zero[index] = 0;
    }
    if macroblock.luma_mode != LUMA_SUBBLOCK_PREDICTION {
        contexts.above_non_zero[above + 8] = 0;
        contexts.left_non_zero[8] = 0;
    }
}

// Reads every coefficient of the macroblock, dequantised, and says whether any block had one.
fn read_residuals(
    bits: &mut BoolDecoder,
    header: &LossyHeader,
    quantizers: &SegmentQuantizers,
    contexts: &mut ContextRow,
    macroblock: &mut MacroblockState,
    column: usize,
) -> Result<bool> {
    let segment = macroblock.segment_id;
    let above = column * 9;
    let probabilities = &header.coefficient_probabilities;
    macroblock.coefficients = [0; 16 * 24];
    macroblock.block_codes = [0; 24];
    let mut first = 0;
    let mut luma_type = BLOCK_TYPE_LUMA_WITH_DC;
    if macroblock.luma_mode != LUMA_SUBBLOCK_PREDICTION {
        let mut y2 = [0i32; 16];
        let context = contexts.above_non_zero[above + 8] + contexts.left_non_zero[8];
        let count = read_coefficients(
            bits,
            probabilities,
            BLOCK_TYPE_Y2,
            context as usize,
            0,
            quantizers.y2_dc[segment],
            quantizers.y2_ac[segment],
            &mut y2,
        )?;
        let flag = (count > 0) as u8;
        contexts.above_non_zero[above + 8] = flag;
        contexts.left_non_zero[8] = flag;
        inverse_walsh_hadamard(&y2, &mut macroblock.coefficients);
        first = 1;
        luma_type = BLOCK_TYPE_LUMA_AFTER_Y2;
    }
    for block_y in 0..4 {
        for block_x in 0..4 {
            let block = block_y * 4 + block_x;
            let context =
                contexts.above_non_zero[above + block_x] + contexts.left_non_zero[block_y];
            let count = read_block(
                bits,
                probabilities,
                luma_type,
                context as usize,
                first,
                quantizers.luma_dc[segment],
                quantizers.luma_ac[segment],
                macroblock,
                LUMA_COEFFICIENT_OFFSET + block * 16,
                block,
            )?;
            let flag = (count > first) as u8;
            contexts.above_non_zero[above + block_x] = flag;
            contexts.left_non_zero[block_y] = flag;
        }
    }
    for plane in 0..2 {
        let offset = if plane == 0 {
            BLUE_COEFFICIENT_OFFSET
        } else {
            RED_COEFFICIENT_OFFSET
        };
        let context_start = 4 + plane * 2;
        for block_y in 0..2 {
            for block_x in 0..2 {
                let block = 16 + plane * 4 + block_y * 2 + block_x;
                let context = contexts.above_non_zero[above + context_start + block_x]
                    + contexts.left_non_zero[context_start + block_y];
                let count = read_block(
                    bits,
                    probabilities,
                    BLOCK_TYPE_CHROMA,
                    context as usize,
                    0,
                    quantizers.chroma_dc[segment],
                    quantizers.chroma_ac[segment],
                    macroblock,
                    offset + (block_y * 2 + block_x) * 16,
                    block,
                )?;
                let flag = (count > 0) as u8;
                contexts.above_non_zero[above + context_start + block_x] = flag;
                contexts.left_non_zero[context_start + block_y] = flag;
            }
        }
    }
    Ok(macroblock.block_codes.iter().any(|&code| code != 0))
}

#[allow(clippy::too_many_arguments)]
fn read_block(
    bits: &mut BoolDecoder,
    probabilities: &[u8],
    block_type: usize,
    context: usize,
    first: usize,
    dc_step: i32,
    ac_step: i32,
    macroblock: &mut MacroblockState,
    offset: usize,
    block: usize,
) -> Result<usize> {
    let mut raster = [0i32; 16];
    raster.copy_from_slice(&macroblock.coefficients[offset..offset + 16]);
    let count = read_coefficients(
        bits,
        probabilities,
        block_type,
        context,
        first,
        dc_step,
        ac_step,
        &mut raster,
    )?;
    macroblock.coefficients[offset..offset + 16].copy_from_slice(&raster);
    macroblock.block_codes[block] = if count > 3 {
        3
    } else if count > 1 {
        2
    } else if raster[0] != 0 {
        1
    } else {
        0
    };
    Ok(count)
}

fn probability_start(block_type: usize, band: usize, context: usize) -> usize {
    ((block_type * COEFFICIENT_BAND_COUNT + band) * CONTEXT_COUNT + context)
        * TOKEN_PROBABILITY_COUNT
}

#[allow(clippy::too_many_arguments)]
fn read_coefficients(
    bits: &mut BoolDecoder,
    probabilities: &[u8],
    block_type: usize,
    context: usize,
    first: usize,
    dc_step: i32,
    ac_step: i32,
    output: &mut [i32; 16],
) -> Result<usize> {
    let mut position = first;
    let mut start = probability_start(block_type, COEFFICIENT_BANDS[position] as usize, context);
    while position < 16 {
        if bits.read_bool(probabilities[start])? == 0 {
            return Ok(position);
        }
        while bits.read_bool(probabilities[start + 1])? == 0 {
            position += 1;
            if position == 16 {
                return Ok(16);
            }
            start = probability_start(block_type, COEFFICIENT_BANDS[position] as usize, 0);
        }
        let (magnitude, next_context) = if bits.read_bool(probabilities[start + 2])? == 0 {
            (1, 1)
        } else {
            (read_large_magnitude(bits, probabilities, start)?, 2)
        };
        let signed_value = if bits.read_bool(PROBABILITY_HALF)? == 1 {
            -magnitude
        } else {
            magnitude
        };
        let step = if position > 0 { ac_step } else { dc_step };
        output[ZIGZAG_ORDER[position] as usize] = (signed_value * step) as i16 as i32;
        if position < 15 {
            start = probability_start(
                block_type,
                COEFFICIENT_BANDS[position + 1] as usize,
                next_context,
            );
        }
        position += 1;
    }
    Ok(16)
}

fn read_large_magnitude(bits: &mut BoolDecoder, probabilities: &[u8], start: usize) -> Result<i32> {
    let token = bits.read_tree(&TOKEN_TREE, probabilities, start, 6)?;
    if token < 5 {
        return Ok(token as i32);
    }
    let category = token - 5;
    let mut extra = 0i32;
    let mut index = 0;
    while index < EXTRA_BIT_ROW_STRIDE
        && EXTRA_BIT_PROBABILITIES[category * EXTRA_BIT_ROW_STRIDE + index] != 0
    {
        extra = extra << 1
            | bits.read_bool(EXTRA_BIT_PROBABILITIES[category * EXTRA_BIT_ROW_STRIDE + index])?;
        index += 1;
    }
    Ok(EXTRA_BIT_BASE[category] as i32 + extra)
}

fn inverse_walsh_hadamard(input: &[i32; 16], coefficients: &mut [i32; 16 * 24]) {
    let mut temporary = [0i32; 16];
    for index in 0..4 {
        let a0 = input[index] + input[12 + index];
        let a1 = input[4 + index] + input[8 + index];
        let a2 = input[4 + index] - input[8 + index];
        let a3 = input[index] - input[12 + index];
        temporary[index] = a0 + a1;
        temporary[8 + index] = a0 - a1;
        temporary[4 + index] = a3 + a2;
        temporary[12 + index] = a3 - a2;
    }
    for row in 0..4 {
        let dc = temporary[row * 4] + 3;
        let a0 = dc + temporary[row * 4 + 3];
        let a1 = temporary[row * 4 + 1] + temporary[row * 4 + 2];
        let a2 = temporary[row * 4 + 1] - temporary[row * 4 + 2];
        let a3 = dc - temporary[row * 4 + 3];
        coefficients[row * 4 * 16] = ((a0 + a1) >> 3) as i16 as i32;
        coefficients[(row * 4 + 1) * 16] = ((a3 + a2) >> 3) as i16 as i32;
        coefficients[(row * 4 + 2) * 16] = ((a0 - a1) >> 3) as i16 as i32;
        coefficients[(row * 4 + 3) * 16] = ((a3 - a2) >> 3) as i16 as i32;
    }
}

fn luma_index(x: isize, y: isize) -> usize {
    ((y + 1) * WORK_BYTES_PER_ROW as isize + x + 1) as usize
}

fn chroma_index(x: isize, y: isize) -> usize {
    ((y + 1) * CHROMA_WORK_BYTES_PER_ROW as isize + x + 1) as usize
}

fn reconstruct(
    frame: &mut LossyFrame,
    macroblock: &MacroblockState,
    luma: &mut [u8],
    blue: &mut [u8],
    red: &mut [u8],
    column: usize,
    row: usize,
) {
    fill_luma_borders(frame, luma, column, row);
    fill_chroma_borders(&frame.chroma_blue, frame.chroma_stride, blue, column, row);
    fill_chroma_borders(&frame.chroma_red, frame.chroma_stride, red, column, row);
    if macroblock.luma_mode == LUMA_SUBBLOCK_PREDICTION {
        for index in 0..16 {
            let origin = luma_index(((index & 3) * 4) as isize, ((index >> 2) * 4) as isize);
            predict_subblock(luma, origin, macroblock.subblock_modes[index]);
            add_residual(
                &macroblock.coefficients,
                LUMA_COEFFICIENT_OFFSET + index * 16,
                luma,
                origin,
                WORK_BYTES_PER_ROW,
            );
        }
    } else {
        predict_whole(
            luma,
            luma_index(0, 0),
            WORK_BYTES_PER_ROW,
            16,
            macroblock.luma_mode,
            column > 0,
            row > 0,
        );
        for index in 0..16 {
            add_residual(
                &macroblock.coefficients,
                LUMA_COEFFICIENT_OFFSET + index * 16,
                luma,
                luma_index(((index & 3) * 4) as isize, ((index >> 2) * 4) as isize),
                WORK_BYTES_PER_ROW,
            );
        }
    }
    for work in [&mut *blue, &mut *red] {
        predict_whole(
            work,
            chroma_index(0, 0),
            CHROMA_WORK_BYTES_PER_ROW,
            8,
            macroblock.chroma_mode,
            column > 0,
            row > 0,
        );
    }
    for index in 0..4 {
        let origin = chroma_index(((index & 1) * 4) as isize, ((index >> 1) * 4) as isize);
        add_residual(
            &macroblock.coefficients,
            BLUE_COEFFICIENT_OFFSET + index * 16,
            blue,
            origin,
            CHROMA_WORK_BYTES_PER_ROW,
        );
        add_residual(
            &macroblock.coefficients,
            RED_COEFFICIENT_OFFSET + index * 16,
            red,
            origin,
            CHROMA_WORK_BYTES_PER_ROW,
        );
    }
    store_block(
        &mut frame.luma,
        frame.luma_stride,
        luma,
        luma_index(0, 0),
        WORK_BYTES_PER_ROW,
        16,
        column * 16,
        row * 16,
    );
    store_block(
        &mut frame.chroma_blue,
        frame.chroma_stride,
        blue,
        chroma_index(0, 0),
        CHROMA_WORK_BYTES_PER_ROW,
        8,
        column * 8,
        row * 8,
    );
    store_block(
        &mut frame.chroma_red,
        frame.chroma_stride,
        red,
        chroma_index(0, 0),
        CHROMA_WORK_BYTES_PER_ROW,
        8,
        column * 8,
        row * 8,
    );
}

#[allow(clippy::too_many_arguments)]
fn store_block(
    plane: &mut [u8],
    stride: usize,
    work: &[u8],
    origin: usize,
    work_stride: usize,
    size: usize,
    x: usize,
    y: usize,
) {
    for line in 0..size {
        let from = origin + line * work_stride;
        let to = (y + line) * stride + x;
        plane[to..to + size].copy_from_slice(&work[from..from + size]);
    }
}

// Edges outside the frame read as 127 above and 129 left, which the format fixes.
fn fill_luma_borders(frame: &LossyFrame, work: &mut [u8], column: usize, row: usize) {
    let x0 = column * 16;
    let y0 = row * 16;
    let stride = frame.luma_stride;
    let top_row = luma_index(-1, -1);
    if row == 0 {
        for index in 0..1 + 16 + 4 {
            work[top_row + index] = ABOVE_EDGE_VALUE;
        }
    } else {
        let above = (y0 - 1) * stride;
        work[top_row] = if column == 0 {
            LEFT_EDGE_VALUE
        } else {
            frame.luma[above + x0 - 1]
        };
        work[top_row + 1..top_row + 17].copy_from_slice(&frame.luma[above + x0..above + x0 + 16]);
        if column < frame.macroblocks_wide - 1 {
            work[top_row + 17..top_row + 21]
                .copy_from_slice(&frame.luma[above + x0 + 16..above + x0 + 20]);
        } else {
            for index in 0..4 {
                work[top_row + 17 + index] = frame.luma[above + x0 + 15];
            }
        }
    }
    for line in 0..16 {
        work[luma_index(-1, line as isize)] = if column == 0 {
            LEFT_EDGE_VALUE
        } else {
            frame.luma[(y0 + line) * stride + x0 - 1]
        };
    }
    for line in [3isize, 7, 11] {
        let to = luma_index(16, line);
        work.copy_within(top_row + 17..top_row + 21, to);
    }
}

fn fill_chroma_borders(plane: &[u8], stride: usize, work: &mut [u8], column: usize, row: usize) {
    let x0 = column * 8;
    let y0 = row * 8;
    let top_row = chroma_index(-1, -1);
    if row == 0 {
        for index in 0..9 {
            work[top_row + index] = ABOVE_EDGE_VALUE;
        }
    } else {
        work[top_row] = if column == 0 {
            LEFT_EDGE_VALUE
        } else {
            plane[(y0 - 1) * stride + x0 - 1]
        };
        let above = (y0 - 1) * stride + x0;
        work[top_row + 1..top_row + 9].copy_from_slice(&plane[above..above + 8]);
    }
    for line in 0..8 {
        work[chroma_index(-1, line as isize)] = if column == 0 {
            LEFT_EDGE_VALUE
        } else {
            plane[(y0 + line) * stride + x0 - 1]
        };
    }
}

fn clip(value: i32) -> u8 {
    value.clamp(0, 255) as u8
}

// The 16x16 luma and 8x8 chroma predictors share their four modes.
fn predict_whole(
    work: &mut [u8],
    origin: usize,
    stride: usize,
    size: usize,
    mode: usize,
    left_available: bool,
    top_available: bool,
) {
    let shift = if size == 16 { 4 } else { 3 };
    match mode {
        0 => {
            let mut sum = 0usize;
            let mut count = 0;
            if top_available {
                for x in 0..size {
                    sum += work[origin - stride + x] as usize;
                }
                count += 1;
            }
            if left_available {
                for y in 0..size {
                    sum += work[origin + y * stride - 1] as usize;
                }
                count += 1;
            }
            let dc = if count == 0 {
                128
            } else if count == 2 {
                (sum + size) >> (shift + 1)
            } else {
                (sum + (size >> 1)) >> shift
            } as u8;
            for y in 0..size {
                work[origin + y * stride..origin + y * stride + size].fill(dc);
            }
        }
        LUMA_VERTICAL_PREDICTION => {
            for y in 0..size {
                work.copy_within(origin - stride..origin - stride + size, origin + y * stride);
            }
        }
        LUMA_HORIZONTAL_PREDICTION => {
            for y in 0..size {
                let value = work[origin + y * stride - 1];
                work[origin + y * stride..origin + y * stride + size].fill(value);
            }
        }
        _ => {
            let top_left = work[origin - stride - 1] as i32;
            for y in 0..size {
                for x in 0..size {
                    work[origin + y * stride + x] = clip(
                        work[origin + y * stride - 1] as i32 + work[origin - stride + x] as i32
                            - top_left,
                    );
                }
            }
        }
    }
}

fn average_three(a: i32, b: i32, c: i32) -> u8 {
    ((a + 2 * b + c + 2) >> 2) as u8
}

fn average_two(a: i32, b: i32) -> u8 {
    ((a + b + 1) >> 1) as u8
}

fn predict_subblock(work: &mut [u8], origin: usize, mode: usize) {
    const BPS: usize = WORK_BYTES_PER_ROW;
    let top_left = work[origin - BPS - 1] as i32;
    let above = |offset: usize| work[origin - BPS + offset] as i32;
    let (a, b, c, d) = (above(0), above(1), above(2), above(3));
    let (e, f, g, h) = (above(4), above(5), above(6), above(7));
    let i = work[origin - 1] as i32;
    let j = work[origin + BPS - 1] as i32;
    let k = work[origin + 2 * BPS - 1] as i32;
    let l = work[origin + 3 * BPS - 1] as i32;
    let mut block = [[0u8; 4]; 4];
    match mode {
        0 => {
            let mut dc = 4i32;
            for index in 0..4 {
                dc += work[origin - BPS + index] as i32 + work[origin + index * BPS - 1] as i32;
            }
            block = [[(dc >> 3) as u8; 4]; 4];
        }
        1 => {
            for (y, row) in block.iter_mut().enumerate() {
                for (x, slot) in row.iter_mut().enumerate() {
                    *slot = clip(
                        work[origin + y * BPS - 1] as i32 + work[origin - BPS + x] as i32
                            - top_left,
                    );
                }
            }
        }
        2 => {
            let vertical = [
                average_three(top_left, a, b),
                average_three(a, b, c),
                average_three(b, c, d),
                average_three(c, d, e),
            ];
            for row in block.iter_mut() {
                *row = vertical;
            }
        }
        3 => {
            let horizontal = [
                average_three(top_left, i, j),
                average_three(i, j, k),
                average_three(j, k, l),
                average_three(k, l, l),
            ];
            for (y, row) in block.iter_mut().enumerate() {
                *row = [horizontal[y]; 4];
            }
        }
        4 => {
            let mut put = |x: usize, y: usize, value: u8| block[y][x] = value;
            put(0, 0, average_three(a, b, c));
            let value = average_three(b, c, d);
            put(1, 0, value);
            put(0, 1, value);
            let value = average_three(c, d, e);
            put(2, 0, value);
            put(1, 1, value);
            put(0, 2, value);
            let value = average_three(d, e, f);
            put(3, 0, value);
            put(2, 1, value);
            put(1, 2, value);
            put(0, 3, value);
            let value = average_three(e, f, g);
            put(3, 1, value);
            put(2, 2, value);
            put(1, 3, value);
            let value = average_three(f, g, h);
            put(3, 2, value);
            put(2, 3, value);
            put(3, 3, average_three(g, h, h));
        }
        5 => {
            let mut put = |x: usize, y: usize, value: u8| block[y][x] = value;
            put(0, 3, average_three(j, k, l));
            let value = average_three(i, j, k);
            put(1, 3, value);
            put(0, 2, value);
            let value = average_three(top_left, i, j);
            put(2, 3, value);
            put(1, 2, value);
            put(0, 1, value);
            let value = average_three(a, top_left, i);
            put(3, 3, value);
            put(2, 2, value);
            put(1, 1, value);
            put(0, 0, value);
            let value = average_three(b, a, top_left);
            put(3, 2, value);
            put(2, 1, value);
            put(1, 0, value);
            let value = average_three(c, b, a);
            put(3, 1, value);
            put(2, 0, value);
            put(3, 0, average_three(d, c, b));
        }
        6 => {
            let mut put = |x: usize, y: usize, value: u8| block[y][x] = value;
            let value = average_two(top_left, a);
            put(0, 0, value);
            put(1, 2, value);
            let value = average_two(a, b);
            put(1, 0, value);
            put(2, 2, value);
            let value = average_two(b, c);
            put(2, 0, value);
            put(3, 2, value);
            put(3, 0, average_two(c, d));
            put(0, 3, average_three(k, j, i));
            put(0, 2, average_three(j, i, top_left));
            let value = average_three(i, top_left, a);
            put(0, 1, value);
            put(1, 3, value);
            let value = average_three(top_left, a, b);
            put(1, 1, value);
            put(2, 3, value);
            let value = average_three(a, b, c);
            put(2, 1, value);
            put(3, 3, value);
            put(3, 1, average_three(b, c, d));
        }
        7 => {
            let mut put = |x: usize, y: usize, value: u8| block[y][x] = value;
            put(0, 0, average_two(a, b));
            let value = average_two(b, c);
            put(1, 0, value);
            put(0, 2, value);
            let value = average_two(c, d);
            put(2, 0, value);
            put(1, 2, value);
            let value = average_two(d, e);
            put(3, 0, value);
            put(2, 2, value);
            put(0, 1, average_three(a, b, c));
            let value = average_three(b, c, d);
            put(1, 1, value);
            put(0, 3, value);
            let value = average_three(c, d, e);
            put(2, 1, value);
            put(1, 3, value);
            let value = average_three(d, e, f);
            put(3, 1, value);
            put(2, 3, value);
            put(3, 2, average_three(e, f, g));
            put(3, 3, average_three(f, g, h));
        }
        8 => {
            let mut put = |x: usize, y: usize, value: u8| block[y][x] = value;
            let value = average_two(i, top_left);
            put(0, 0, value);
            put(2, 1, value);
            let value = average_two(j, i);
            put(0, 1, value);
            put(2, 2, value);
            let value = average_two(k, j);
            put(0, 2, value);
            put(2, 3, value);
            put(0, 3, average_two(l, k));
            put(3, 0, average_three(a, b, c));
            put(2, 0, average_three(top_left, a, b));
            let value = average_three(i, top_left, a);
            put(1, 0, value);
            put(3, 1, value);
            let value = average_three(j, i, top_left);
            put(1, 1, value);
            put(3, 2, value);
            let value = average_three(k, j, i);
            put(1, 2, value);
            put(3, 3, value);
            put(1, 3, average_three(l, k, j));
        }
        _ => {
            let mut put = |x: usize, y: usize, value: u8| block[y][x] = value;
            put(0, 0, average_two(i, j));
            let value = average_two(j, k);
            put(2, 0, value);
            put(0, 1, value);
            let value = average_two(k, l);
            put(2, 1, value);
            put(0, 2, value);
            put(1, 0, average_three(i, j, k));
            let value = average_three(j, k, l);
            put(3, 0, value);
            put(1, 1, value);
            let value = average_three(k, l, l);
            put(3, 1, value);
            put(1, 2, value);
            for (x, y) in [(3, 2), (2, 2), (0, 3), (1, 3), (2, 3), (3, 3)] {
                put(x, y, l as u8);
            }
        }
    }
    for (y, row) in block.iter().enumerate() {
        work[origin + y * BPS..origin + y * BPS + 4].copy_from_slice(row);
    }
}

fn multiply_one(value: i32) -> i32 {
    (value.wrapping_mul(TRANSFORM_SCALE_ONE) >> 16).wrapping_add(value)
}

fn multiply_two(value: i32) -> i32 {
    value.wrapping_mul(TRANSFORM_SCALE_TWO) >> 16
}

fn add_residual(
    coefficients: &[i32],
    offset: usize,
    work: &mut [u8],
    origin: usize,
    stride: usize,
) {
    if coefficients[offset..offset + 16]
        .iter()
        .all(|&value| value == 0)
    {
        return;
    }
    let mut temporary = [0i32; 16];
    for index in 0..4 {
        let in0 = coefficients[offset + index];
        let in4 = coefficients[offset + 4 + index];
        let in8 = coefficients[offset + 8 + index];
        let in12 = coefficients[offset + 12 + index];
        let a = in0.wrapping_add(in8);
        let b = in0.wrapping_sub(in8);
        let c = multiply_two(in4).wrapping_sub(multiply_one(in12));
        let d = multiply_one(in4).wrapping_add(multiply_two(in12));
        temporary[index * 4] = a.wrapping_add(d);
        temporary[index * 4 + 1] = b.wrapping_add(c);
        temporary[index * 4 + 2] = b.wrapping_sub(c);
        temporary[index * 4 + 3] = a.wrapping_sub(d);
    }
    for line in 0..4 {
        let dc = temporary[line].wrapping_add(DC_TRANSFORM_ROUND);
        let a = dc.wrapping_add(temporary[8 + line]);
        let b = dc.wrapping_sub(temporary[8 + line]);
        let c = multiply_two(temporary[4 + line]).wrapping_sub(multiply_one(temporary[12 + line]));
        let d = multiply_one(temporary[4 + line]).wrapping_add(multiply_two(temporary[12 + line]));
        let row = origin + line * stride;
        work[row] = clip(work[row] as i32 + (a.wrapping_add(d) >> 3));
        work[row + 1] = clip(work[row + 1] as i32 + (b.wrapping_add(c) >> 3));
        work[row + 2] = clip(work[row + 2] as i32 + (b.wrapping_sub(c) >> 3));
        work[row + 3] = clip(work[row + 3] as i32 + (a.wrapping_sub(d) >> 3));
    }
}

fn clamp_signed(value: i32, limit: i32) -> i32 {
    if value < -limit {
        -limit
    } else if value > limit - 1 {
        limit - 1
    } else {
        value
    }
}

fn signed_byte(value: i32) -> i32 {
    clamp_signed(value, 128)
}

fn signed_nibble(value: i32) -> i32 {
    clamp_signed(value, 16)
}

fn sample(plane: &[u8], at: usize, step: usize, behind: bool, distance: usize) -> i32 {
    if behind {
        plane[at - distance * step] as i32
    } else {
        plane[at + distance * step] as i32
    }
}

fn needs_simple_filter(plane: &[u8], at: usize, step: usize, threshold: i32) -> bool {
    4 * (sample(plane, at, step, true, 1) - sample(plane, at, step, false, 0)).abs()
        + (sample(plane, at, step, true, 2) - sample(plane, at, step, false, 1)).abs()
        <= threshold
}

fn needs_filter(
    plane: &[u8],
    at: usize,
    step: usize,
    edge_threshold: i32,
    interior_threshold: i32,
) -> bool {
    if !needs_simple_filter(plane, at, step, edge_threshold) {
        return false;
    }
    let p3 = sample(plane, at, step, true, 4);
    let p2 = sample(plane, at, step, true, 3);
    let p1 = sample(plane, at, step, true, 2);
    let p0 = sample(plane, at, step, true, 1);
    let q0 = sample(plane, at, step, false, 0);
    let q1 = sample(plane, at, step, false, 1);
    let q2 = sample(plane, at, step, false, 2);
    let q3 = sample(plane, at, step, false, 3);
    (p3 - p2).abs() <= interior_threshold
        && (p2 - p1).abs() <= interior_threshold
        && (p1 - p0).abs() <= interior_threshold
        && (q3 - q2).abs() <= interior_threshold
        && (q2 - q1).abs() <= interior_threshold
        && (q1 - q0).abs() <= interior_threshold
}

fn high_variance(plane: &[u8], at: usize, step: usize, threshold: i32) -> bool {
    (sample(plane, at, step, true, 2) - sample(plane, at, step, true, 1)).abs() > threshold
        || (sample(plane, at, step, false, 1) - sample(plane, at, step, false, 0)).abs() > threshold
}

fn filter_edge_pair(plane: &mut [u8], at: usize, step: usize) {
    let p1 = plane[at - 2 * step] as i32;
    let p0 = plane[at - step] as i32;
    let q0 = plane[at] as i32;
    let q1 = plane[at + step] as i32;
    let a = 3 * (q0 - p0) + signed_byte(p1 - q1);
    let a1 = signed_nibble((a + 4) >> 3);
    let a2 = signed_nibble((a + 3) >> 3);
    plane[at - step] = clip(p0 + a2);
    plane[at] = clip(q0 - a1);
}

fn filter_inner_four(plane: &mut [u8], at: usize, step: usize) {
    let p1 = plane[at - 2 * step] as i32;
    let p0 = plane[at - step] as i32;
    let q0 = plane[at] as i32;
    let q1 = plane[at + step] as i32;
    let a = 3 * (q0 - p0);
    let a1 = signed_nibble((a + 4) >> 3);
    let a2 = signed_nibble((a + 3) >> 3);
    let a3 = (a1 + 1) >> 1;
    plane[at - 2 * step] = clip(p1 + a3);
    plane[at - step] = clip(p0 + a2);
    plane[at] = clip(q0 - a1);
    plane[at + step] = clip(q1 - a3);
}

fn filter_edge_six(plane: &mut [u8], at: usize, step: usize) {
    let p2 = plane[at - 3 * step] as i32;
    let p1 = plane[at - 2 * step] as i32;
    let p0 = plane[at - step] as i32;
    let q0 = plane[at] as i32;
    let q1 = plane[at + step] as i32;
    let q2 = plane[at + 2 * step] as i32;
    let a = signed_byte(3 * (q0 - p0) + signed_byte(p1 - q1));
    let a1 = (27 * a + 63) >> 7;
    let a2 = (18 * a + 63) >> 7;
    let a3 = (9 * a + 63) >> 7;
    plane[at - 3 * step] = clip(p2 + a3);
    plane[at - 2 * step] = clip(p1 + a2);
    plane[at - step] = clip(p0 + a1);
    plane[at] = clip(q0 - a1);
    plane[at + step] = clip(q1 - a2);
    plane[at + 2 * step] = clip(q2 - a3);
}

struct LoopSettings {
    limit: i32,
    interior: i32,
    high_variance: i32,
}

fn filter_loop(
    plane: &mut [u8],
    start: usize,
    across: usize,
    along: usize,
    count: usize,
    settings: &LoopSettings,
    macroblock_edge: bool,
) {
    let edge_threshold = 2 * settings.limit + 1;
    let mut at = start;
    for _ in 0..count {
        if needs_filter(plane, at, across, edge_threshold, settings.interior) {
            if high_variance(plane, at, across, settings.high_variance) {
                filter_edge_pair(plane, at, across);
            } else if macroblock_edge {
                filter_edge_six(plane, at, across);
            } else {
                filter_inner_four(plane, at, across);
            }
        }
        at += along;
    }
}

fn simple_filter_loop(plane: &mut [u8], start: usize, across: usize, along: usize, limit: i32) {
    let threshold = 2 * limit + 1;
    let mut at = start;
    for _ in 0..16 {
        if needs_simple_filter(plane, at, across, threshold) {
            filter_edge_pair(plane, at, across);
        }
        at += along;
    }
}

fn apply_loop_filter(frame: &mut LossyFrame, header: &LossyHeader) {
    for row in 0..frame.macroblocks_high {
        for column in 0..frame.macroblocks_wide {
            let filter = frame.filters[row * frame.macroblocks_wide + column];
            if filter.limit == 0 {
                continue;
            }
            let luma_at = row * 16 * frame.luma_stride + column * 16;
            let chroma_at = row * 8 * frame.chroma_stride + column * 8;
            if header.simple_filter {
                filter_simple(frame, filter, luma_at, column, row);
            } else {
                filter_complex(frame, filter, luma_at, chroma_at, column, row);
            }
        }
    }
}

fn filter_simple(
    frame: &mut LossyFrame,
    filter: MacroblockFilter,
    luma_at: usize,
    column: usize,
    row: usize,
) {
    let stride = frame.luma_stride;
    if column > 0 {
        simple_filter_loop(&mut frame.luma, luma_at, 1, stride, filter.limit + 4);
    }
    if filter.inner {
        for edge in (4..16).step_by(4) {
            simple_filter_loop(&mut frame.luma, luma_at + edge, 1, stride, filter.limit);
        }
    }
    if row > 0 {
        simple_filter_loop(&mut frame.luma, luma_at, stride, 1, filter.limit + 4);
    }
    if filter.inner {
        for edge in (4..16).step_by(4) {
            simple_filter_loop(
                &mut frame.luma,
                luma_at + edge * stride,
                stride,
                1,
                filter.limit,
            );
        }
    }
}

fn filter_complex(
    frame: &mut LossyFrame,
    filter: MacroblockFilter,
    luma_at: usize,
    chroma_at: usize,
    column: usize,
    row: usize,
) {
    let stride = frame.luma_stride;
    let chroma_stride = frame.chroma_stride;
    let edge = LoopSettings {
        limit: filter.limit + 4,
        interior: filter.interior_limit,
        high_variance: filter.high_variance_threshold,
    };
    let inner = LoopSettings {
        limit: filter.limit,
        interior: filter.interior_limit,
        high_variance: filter.high_variance_threshold,
    };
    if column > 0 {
        filter_loop(&mut frame.luma, luma_at, 1, stride, 16, &edge, true);
        filter_loop(
            &mut frame.chroma_blue,
            chroma_at,
            1,
            chroma_stride,
            8,
            &edge,
            true,
        );
        filter_loop(
            &mut frame.chroma_red,
            chroma_at,
            1,
            chroma_stride,
            8,
            &edge,
            true,
        );
    }
    if filter.inner {
        for offset in (4..16).step_by(4) {
            filter_loop(
                &mut frame.luma,
                luma_at + offset,
                1,
                stride,
                16,
                &inner,
                false,
            );
        }
        filter_loop(
            &mut frame.chroma_blue,
            chroma_at + 4,
            1,
            chroma_stride,
            8,
            &inner,
            false,
        );
        filter_loop(
            &mut frame.chroma_red,
            chroma_at + 4,
            1,
            chroma_stride,
            8,
            &inner,
            false,
        );
    }
    if row > 0 {
        filter_loop(&mut frame.luma, luma_at, stride, 1, 16, &edge, true);
        filter_loop(
            &mut frame.chroma_blue,
            chroma_at,
            chroma_stride,
            1,
            8,
            &edge,
            true,
        );
        filter_loop(
            &mut frame.chroma_red,
            chroma_at,
            chroma_stride,
            1,
            8,
            &edge,
            true,
        );
    }
    if filter.inner {
        for offset in (4..16).step_by(4) {
            filter_loop(
                &mut frame.luma,
                luma_at + offset * stride,
                stride,
                1,
                16,
                &inner,
                false,
            );
        }
        filter_loop(
            &mut frame.chroma_blue,
            chroma_at + 4 * chroma_stride,
            chroma_stride,
            1,
            8,
            &inner,
            false,
        );
        filter_loop(
            &mut frame.chroma_red,
            chroma_at + 4 * chroma_stride,
            chroma_stride,
            1,
            8,
            &inner,
            false,
        );
    }
}

fn multiply_high(value: i32, coefficient: i32) -> i32 {
    (value * coefficient) >> 8
}

fn clip_colour(value: i32) -> u8 {
    if value & !COLOUR_OVERFLOW_MASK == 0 {
        (value >> COLOUR_FIX_BITS) as u8
    } else if value < 0 {
        0
    } else {
        255
    }
}

fn write_rgb(output: &mut [u8], at: usize, y: i32, u: i32, v: i32) {
    let luma = multiply_high(y, 19077);
    output[at] = clip_colour(luma + multiply_high(v, 26149) - 14234);
    output[at + 1] = clip_colour(luma - multiply_high(u, 6419) - multiply_high(v, 13320) + 8708);
    output[at + 2] = clip_colour(luma + multiply_high(u, 33050) - 17685);
}

// Upsamples chroma the way libwebp's default output does, so the pixels equal its.
fn yuv_to_image(frame: &LossyFrame, alpha_plane: Option<&[u8]>) -> Result<PixelImage> {
    let width = frame.width;
    let height = frame.height;
    let channels = if alpha_plane.is_none() { 3 } else { 4 };
    let mut samples = vec![0u8; width * height * channels];
    let chroma_rows = divide_up(height, 2);
    upsample_row(frame, 0, None, 0, 0, &mut samples, channels);
    for pair in 1..chroma_rows {
        upsample_row(
            frame,
            pair * 2 - 1,
            Some(pair * 2),
            pair - 1,
            pair,
            &mut samples,
            channels,
        );
    }
    if height.is_multiple_of(2) {
        upsample_row(
            frame,
            height - 1,
            None,
            chroma_rows - 1,
            chroma_rows - 1,
            &mut samples,
            channels,
        );
    }
    if let Some(plane) = alpha_plane {
        for pixel in 0..width * height {
            samples[pixel * 4 + 3] = plane[pixel];
        }
    }
    let layout = if alpha_plane.is_none() {
        PixelLayout::Rgb
    } else {
        PixelLayout::Rgba
    };
    PixelImage::from_samples(width, height, layout, 8, samples)
}

fn load_chroma(frame: &LossyFrame, row: usize, x: usize) -> u32 {
    frame.chroma_blue[row * frame.chroma_stride + x] as u32
        | (frame.chroma_red[row * frame.chroma_stride + x] as u32) << 16
}

fn upsample_row(
    frame: &LossyFrame,
    top_row: usize,
    bottom_row: Option<usize>,
    top_chroma: usize,
    current_chroma: usize,
    samples: &mut [u8],
    channels: usize,
) {
    let width = frame.width;
    let last_pair = (width - 1) >> 1;
    let mut top_left = load_chroma(frame, top_chroma, 0);
    let mut left = load_chroma(frame, current_chroma, 0);
    let mut emit = |row: usize, x: usize, chroma: u32| {
        write_rgb(
            samples,
            (row * width + x) * channels,
            frame.luma[row * frame.luma_stride + x] as i32,
            (chroma & 0xFF) as i32,
            (chroma >> 16) as i32,
        );
    };
    emit(top_row, 0, (3 * top_left + left + 0x00020002) >> 2);
    if let Some(bottom) = bottom_row {
        emit(bottom, 0, (3 * left + top_left + 0x00020002) >> 2);
    }
    for x in 1..=last_pair {
        let top = load_chroma(frame, top_chroma, x);
        let current = load_chroma(frame, current_chroma, x);
        let average = top_left + top + left + current + 0x00080008;
        let diagonal_one_two = (average + 2 * (top + left)) >> 3;
        let diagonal_zero_three = (average + 2 * (top_left + current)) >> 3;
        emit(top_row, 2 * x - 1, (diagonal_one_two + top_left) >> 1);
        emit(top_row, 2 * x, (diagonal_zero_three + top) >> 1);
        if let Some(bottom) = bottom_row {
            emit(bottom, 2 * x - 1, (diagonal_zero_three + left) >> 1);
            emit(bottom, 2 * x, (diagonal_one_two + current) >> 1);
        }
        top_left = top;
        left = current;
    }
    if width.is_multiple_of(2) {
        emit(top_row, width - 1, (3 * top_left + left + 0x00020002) >> 2);
        if let Some(bottom) = bottom_row {
            emit(bottom, width - 1, (3 * left + top_left + 0x00020002) >> 2);
        }
    }
}
