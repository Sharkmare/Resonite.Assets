use crate::error::{invalid_data, Result};

const LOSSLESS_SIGNATURE: u8 = 0x2F;
const LOSSLESS_HEADER_BYTES: usize = 5;
const MAX_PREFIX_BITS: usize = 15;
const FAST_TABLE_BITS: usize = 8;
const LITERAL_CODES: usize = 256;
const LENGTH_CODES: usize = 24;
const DISTANCE_CODES: usize = 40;
const MAX_CACHE_BITS: usize = 11;
const CODE_LENGTH_CODES: usize = 19;
const MAX_DISTANCE_CODE: i32 = 120;
const CACHE_MULTIPLIER: u32 = 0x1e35a7bd;
const OPAQUE_BLACK: u32 = 0xFF000000;

const CODE_LENGTH_ORDER: [usize; 19] = [
    17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
];

const DISTANCE_MAP: [i8; 240] = [
    0, 1, 1, 0, 1, 1, -1, 1, 0, 2, 2, 0, 1, 2, -1, 2, 2, 1, -2, 1, 2, 2, -2, 2, 0, 3, 3, 0, 1, 3,
    -1, 3, 3, 1, -3, 1, 2, 3, -2, 3, 3, 2, -3, 2, 0, 4, 4, 0, 1, 4, -1, 4, 4, 1, -4, 1, 3, 3, -3,
    3, 2, 4, -2, 4, 4, 2, -4, 2, 0, 5, 3, 4, -3, 4, 4, 3, -4, 3, 5, 0, 1, 5, -1, 5, 5, 1, -5, 1, 2,
    5, -2, 5, 5, 2, -5, 2, 4, 4, -4, 4, 3, 5, -3, 5, 5, 3, -5, 3, 0, 6, 6, 0, 1, 6, -1, 6, 6, 1,
    -6, 1, 2, 6, -2, 6, 6, 2, -6, 2, 4, 5, -4, 5, 5, 4, -5, 4, 3, 6, -3, 6, 6, 3, -6, 3, 0, 7, 7,
    0, 1, 7, -1, 7, 5, 5, -5, 5, 7, 1, -7, 1, 4, 6, -4, 6, 6, 4, -6, 4, 2, 7, -2, 7, 7, 2, -7, 2,
    3, 7, -3, 7, 7, 3, -7, 3, 5, 6, -5, 6, 6, 5, -6, 5, 8, 0, 4, 7, -4, 7, 7, 4, -7, 4, 8, 1, 8, 2,
    6, 6, -6, 6, 8, 3, 5, 7, -5, 7, 7, 5, -7, 5, 8, 4, 6, 7, -6, 7, 7, 6, -7, 6, 8, 5, 7, 7, -7, 7,
    8, 6, 8, 7,
];

pub struct LosslessBits<'a> {
    data: &'a [u8],
    end: usize,
    total_bits: i64,
    buffer: u64,
    buffered_bits: usize,
    position: usize,
    consumed_bits: i64,
}

impl<'a> LosslessBits<'a> {
    pub fn new(data: &'a [u8], start: usize, end: usize) -> LosslessBits<'a> {
        LosslessBits {
            data,
            end,
            total_bits: (end - start) as i64 * 8,
            buffer: 0,
            buffered_bits: 0,
            position: start,
            consumed_bits: 0,
        }
    }

    fn overran(&self) -> bool {
        self.consumed_bits > self.total_bits
    }

    fn peek(&mut self, count: usize) -> u32 {
        while self.buffered_bits < count {
            if self.position < self.end {
                self.buffer |= (self.data[self.position] as u64) << self.buffered_bits;
            }
            self.position += 1;
            self.buffered_bits += 8;
        }
        (self.buffer & ((1u64 << count) - 1)) as u32
    }

    fn skip(&mut self, count: usize) {
        self.buffer >>= count;
        self.buffered_bits -= count;
        self.consumed_bits += count as i64;
    }

    fn read(&mut self, count: usize) -> Result<u32> {
        if count == 0 {
            return Ok(0);
        }
        let value = self.peek(count);
        self.skip(count);
        if self.overran() {
            return Err(invalid_data("The lossless WebP data ends early."));
        }
        Ok(value)
    }
}

struct PrefixCode {
    single_symbol: i32,
    counts: [i32; MAX_PREFIX_BITS + 1],
    symbols: Vec<i32>,
    fast: [u16; 1 << FAST_TABLE_BITS],
}

fn reverse_bits(value: i32, count: usize) -> i32 {
    let mut reversed = 0;
    for bit in 0..count {
        reversed |= ((value >> bit) & 1) << (count - 1 - bit);
    }
    reversed
}

impl PrefixCode {
    fn from_lengths(lengths: &[i32]) -> Result<PrefixCode> {
        let mut code = PrefixCode {
            single_symbol: -1,
            counts: [0; MAX_PREFIX_BITS + 1],
            symbols: Vec::new(),
            fast: [0; 1 << FAST_TABLE_BITS],
        };
        let mut used = 0usize;
        let mut last = 0usize;
        for (symbol, &length) in lengths.iter().enumerate() {
            if length == 0 {
                continue;
            }
            code.counts[length as usize] += 1;
            used += 1;
            last = symbol;
        }
        if used == 0 {
            return Err(invalid_data("A lossless WebP prefix code has no symbols."));
        }
        if used == 1 {
            code.single_symbol = last as i32;
            return Ok(code);
        }
        let mut kraft: i64 = 0;
        for (length, &count) in code.counts.iter().enumerate().skip(1) {
            kraft += (count as i64) << (MAX_PREFIX_BITS - length);
        }
        if kraft != 1i64 << MAX_PREFIX_BITS {
            return Err(invalid_data("A lossless WebP prefix code is not complete."));
        }
        let mut offsets = [0usize; MAX_PREFIX_BITS + 2];
        for length in 1..=MAX_PREFIX_BITS {
            offsets[length + 1] = offsets[length] + code.counts[length] as usize;
        }
        code.symbols = vec![0; used];
        let mut next = offsets;
        for (symbol, &length) in lengths.iter().enumerate() {
            if length != 0 {
                code.symbols[next[length as usize]] = symbol as i32;
                next[length as usize] += 1;
            }
        }
        let mut canonical = 0i32;
        let mut index = 0usize;
        for length in 1..=FAST_TABLE_BITS {
            for slot in 0..code.counts[length] {
                let reversed = reverse_bits(canonical + slot, length);
                let mut fill = reversed as usize;
                while fill < 1 << FAST_TABLE_BITS {
                    code.fast[fill] =
                        (code.symbols[index + slot as usize] << 4 | length as i32) as u16;
                    fill += 1 << length;
                }
            }
            index += code.counts[length] as usize;
            canonical = (canonical + code.counts[length]) << 1;
        }
        Ok(code)
    }

    fn decode(&self, bits: &mut LosslessBits) -> Result<i32> {
        if self.single_symbol >= 0 {
            return Ok(self.single_symbol);
        }
        let peeked = bits.peek(MAX_PREFIX_BITS);
        let entry = self.fast[(peeked & ((1 << FAST_TABLE_BITS) - 1)) as usize];
        if entry != 0 {
            bits.skip((entry & 15) as usize);
            return Ok((entry >> 4) as i32);
        }
        let mut code: i32 = 0;
        let mut first: i32 = 0;
        let mut index: i32 = 0;
        for length in 1..=MAX_PREFIX_BITS {
            code |= ((peeked >> (length - 1)) & 1) as i32;
            let count = self.counts[length];
            if code - count < first {
                bits.skip(length);
                return Ok(self.symbols[(index + code - first) as usize]);
            }
            index += count;
            first = (first + count) << 1;
            code <<= 1;
        }
        Err(invalid_data(
            "A lossless WebP prefix code matched no symbol.",
        ))
    }
}

struct PrefixGroup {
    green: PrefixCode,
    red: PrefixCode,
    blue: PrefixCode,
    alpha: PrefixCode,
    distance: PrefixCode,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum TransformKind {
    Predictor = 0,
    CrossColor = 1,
    SubtractGreen = 2,
    ColourIndexing = 3,
}

impl TransformKind {
    fn from_code(code: u32) -> TransformKind {
        match code {
            0 => TransformKind::Predictor,
            1 => TransformKind::CrossColor,
            2 => TransformKind::SubtractGreen,
            _ => TransformKind::ColourIndexing,
        }
    }

    fn name(self) -> &'static str {
        match self {
            TransformKind::Predictor => "Predictor",
            TransformKind::CrossColor => "CrossColor",
            TransformKind::SubtractGreen => "SubtractGreen",
            TransformKind::ColourIndexing => "ColourIndexing",
        }
    }
}

struct Transform {
    kind: TransformKind,
    bits: usize,
    width: usize,
    height: usize,
    data: Vec<u32>,
}

fn divide_up(value: usize, divisor: usize) -> usize {
    value.div_ceil(divisor)
}

pub struct LosslessImage {
    pub argb: Vec<u32>,
    pub width: usize,
    pub height: usize,
    pub alpha_hint: bool,
}

// Decodes a VP8L bitstream to ARGB, from its 5 byte header on.
pub fn decode_lossless(file: &[u8], start: usize, length: usize) -> Result<LosslessImage> {
    if length < LOSSLESS_HEADER_BYTES || file[start] != LOSSLESS_SIGNATURE {
        return Err(invalid_data(
            "The VP8L chunk does not start with its 0x2F signature.",
        ));
    }
    let mut bits = LosslessBits::new(file, start + 1, start + length);
    let width = bits.read(14)? as usize + 1;
    let height = bits.read(14)? as usize + 1;
    let alpha_hint = bits.read(1)? != 0;
    let version = bits.read(3)?;
    if version != 0 {
        return Err(invalid_data(format!(
            "The VP8L version is {version}, not 0."
        )));
    }
    Ok(LosslessImage {
        argb: decode_lossless_image(&mut bits, width, height)?,
        width,
        height,
        alpha_hint,
    })
}

// Decodes a headerless image stream, as an ALPH chunk holds, with transforms and prefix groups.
pub fn decode_lossless_image(
    bits: &mut LosslessBits,
    width: usize,
    height: usize,
) -> Result<Vec<u32>> {
    let mut transforms: Vec<Transform> = Vec::new();
    let mut seen = [false; 4];
    let mut coded_width = width;
    while bits.read(1)? != 0 {
        let kind = TransformKind::from_code(bits.read(2)?);
        if seen[kind as usize] {
            return Err(invalid_data(format!(
                "The lossless WebP uses the {} transform twice.",
                kind.name()
            )));
        }
        seen[kind as usize] = true;
        match kind {
            TransformKind::Predictor | TransformKind::CrossColor => {
                let tile_bits = bits.read(3)? as usize + 2;
                let tiles_wide = divide_up(coded_width, 1 << tile_bits);
                let tiles_high = divide_up(height, 1 << tile_bits);
                transforms.push(Transform {
                    kind,
                    bits: tile_bits,
                    width: coded_width,
                    height,
                    data: decode_entropy_coded(bits, tiles_wide, tiles_high, false)?,
                });
            }
            TransformKind::SubtractGreen => transforms.push(Transform {
                kind,
                bits: 0,
                width: coded_width,
                height,
                data: Vec::new(),
            }),
            TransformKind::ColourIndexing => {
                let table_size = bits.read(8)? as usize + 1;
                let mut table = decode_entropy_coded(bits, table_size, 1, false)?;
                for index in 1..table.len() {
                    table[index] = add_pixels(table[index], table[index - 1]);
                }
                let pack_bits = if table_size <= 2 {
                    3
                } else if table_size <= 4 {
                    2
                } else if table_size <= 16 {
                    1
                } else {
                    0
                };
                transforms.push(Transform {
                    kind,
                    bits: pack_bits,
                    width: coded_width,
                    height,
                    data: table,
                });
                coded_width = divide_up(coded_width, 1 << pack_bits);
            }
        }
    }
    let mut pixels = decode_entropy_coded(bits, coded_width, height, true)?;
    for transform in transforms.iter().rev() {
        pixels = apply_inverse(transform, pixels);
    }
    Ok(pixels)
}

fn decode_entropy_coded(
    bits: &mut LosslessBits,
    width: usize,
    height: usize,
    top_level: bool,
) -> Result<Vec<u32>> {
    let mut cache_bits = 0usize;
    if bits.read(1)? != 0 {
        cache_bits = bits.read(4)? as usize;
        if !(1..=MAX_CACHE_BITS).contains(&cache_bits) {
            return Err(invalid_data(format!(
                "The lossless WebP colour cache has {cache_bits} bits, not 1 to {MAX_CACHE_BITS}."
            )));
        }
    }
    let mut prefix_bits = 0usize;
    let mut group_count = 1usize;
    let mut entropy_image: Option<Vec<u32>> = None;
    if top_level && bits.read(1)? != 0 {
        prefix_bits = bits.read(3)? as usize + 2;
        let image = decode_entropy_coded(
            bits,
            divide_up(width, 1 << prefix_bits),
            divide_up(height, 1 << prefix_bits),
            false,
        )?;
        for &entry in &image {
            group_count = group_count.max(((entry >> 8) & 0xFFFF) as usize + 1);
        }
        entropy_image = Some(image);
    }
    let cache_size = if cache_bits == 0 { 0 } else { 1 << cache_bits };
    let mut groups = Vec::with_capacity(group_count);
    for _ in 0..group_count {
        groups.push(PrefixGroup {
            green: read_prefix_code(bits, LITERAL_CODES + LENGTH_CODES + cache_size)?,
            red: read_prefix_code(bits, LITERAL_CODES)?,
            blue: read_prefix_code(bits, LITERAL_CODES)?,
            alpha: read_prefix_code(bits, LITERAL_CODES)?,
            distance: read_prefix_code(bits, DISTANCE_CODES)?,
        });
    }
    decode_pixels(
        bits,
        width,
        height,
        &groups,
        entropy_image.as_deref(),
        prefix_bits,
        cache_bits,
    )
}

fn read_prefix_code(bits: &mut LosslessBits, alphabet_size: usize) -> Result<PrefixCode> {
    let mut lengths = vec![0i32; alphabet_size];
    if bits.read(1)? != 0 {
        let symbol_count = bits.read(1)? + 1;
        let first_is_eight_bits = bits.read(1)? != 0;
        let first = bits.read(if first_is_eight_bits { 8 } else { 1 })? as usize;
        if first >= alphabet_size {
            return Err(invalid_data(
                "A simple lossless WebP prefix code names a symbol past its alphabet.",
            ));
        }
        lengths[first] = 1;
        if symbol_count == 2 {
            let second = bits.read(8)? as usize;
            if second >= alphabet_size {
                return Err(invalid_data(
                    "A simple lossless WebP prefix code names a symbol past its alphabet.",
                ));
            }
            lengths[second] = 1;
        }
        return PrefixCode::from_lengths(&lengths);
    }
    let mut length_code_lengths = [0i32; CODE_LENGTH_CODES];
    let length_code_count = bits.read(4)? as usize + 4;
    if length_code_count > CODE_LENGTH_CODES {
        return Err(invalid_data(
            "A lossless WebP prefix code gives too many code length codes.",
        ));
    }
    for &slot in CODE_LENGTH_ORDER.iter().take(length_code_count) {
        length_code_lengths[slot] = bits.read(3)? as i32;
    }
    let length_code = PrefixCode::from_lengths(&length_code_lengths)?;
    let mut max_tokens = alphabet_size as i64;
    if bits.read(1)? != 0 {
        let length_bits = 2 + 2 * bits.read(3)? as usize;
        max_tokens = 2 + bits.read(length_bits)? as i64;
        if max_tokens > alphabet_size as i64 {
            return Err(invalid_data(
                "A lossless WebP prefix code reads more symbols than its alphabet holds.",
            ));
        }
    }
    let mut symbol = 0usize;
    let mut previous = 8i32;
    while symbol < alphabet_size && max_tokens > 0 {
        max_tokens -= 1;
        let token = length_code.decode(bits)?;
        if token < 16 {
            lengths[symbol] = token;
            symbol += 1;
            if token != 0 {
                previous = token;
            }
            continue;
        }
        let (repeat, value) = match token {
            16 => (3 + bits.read(2)? as usize, previous),
            17 => (3 + bits.read(3)? as usize, 0),
            _ => (11 + bits.read(7)? as usize, 0),
        };
        if symbol + repeat > alphabet_size {
            return Err(invalid_data(
                "A lossless WebP prefix code repeats past its alphabet.",
            ));
        }
        for _ in 0..repeat {
            lengths[symbol] = value;
            symbol += 1;
        }
    }
    PrefixCode::from_lengths(&lengths)
}

fn decode_pixels(
    bits: &mut LosslessBits,
    width: usize,
    height: usize,
    groups: &[PrefixGroup],
    entropy_image: Option<&[u32]>,
    prefix_bits: usize,
    cache_bits: usize,
) -> Result<Vec<u32>> {
    let total = width * height;
    let mut pixels = vec![0u32; total];
    let mut cache: Option<Vec<u32>> = (cache_bits != 0).then(|| vec![0u32; 1 << cache_bits]);
    let cache_shift = 32 - cache_bits;
    let tiles_wide = if entropy_image.is_none() {
        0
    } else {
        divide_up(width, 1 << prefix_bits)
    };
    let tile_mask = (1usize << prefix_bits) - 1;
    let group_at = |x: usize, y: usize| -> &PrefixGroup {
        let image = entropy_image.expect("an entropy image selects the group");
        let entry = image[(y >> prefix_bits) * tiles_wide + (x >> prefix_bits)];
        &groups[((entry >> 8) & 0xFFFF) as usize]
    };
    let cache_slot = |argb: u32| (argb.wrapping_mul(CACHE_MULTIPLIER) >> cache_shift) as usize;
    let mut position = 0usize;
    let (mut x, mut y) = (0usize, 0usize);
    let mut group = &groups[0];
    while position < total {
        if entropy_image.is_some() && (x & tile_mask) == 0 {
            group = group_at(x, y);
        }
        let symbol = group.green.decode(bits)? as usize;
        if symbol < LITERAL_CODES {
            let red = group.red.decode(bits)? as u32;
            let blue = group.blue.decode(bits)? as u32;
            let alpha = group.alpha.decode(bits)? as u32;
            let argb = alpha << 24 | red << 16 | (symbol as u32) << 8 | blue;
            pixels[position] = argb;
            position += 1;
            if let Some(cache) = cache.as_mut() {
                cache[cache_slot(argb)] = argb;
            }
            x += 1;
            if x == width {
                x = 0;
                y += 1;
            }
        } else if symbol < LITERAL_CODES + LENGTH_CODES {
            let length = read_prefix_value(bits, symbol - LITERAL_CODES)? as usize;
            let distance_symbol = group.distance.decode(bits)? as usize;
            let distance_code = read_prefix_value(bits, distance_symbol)?;
            let distance = distance_from_code(distance_code, width) as usize;
            if distance > position || position + length > total {
                return Err(invalid_data(format!(
                    "A lossless WebP back reference of {length} pixels at distance {distance} leaves the image at pixel {position}."
                )));
            }
            for _ in 0..length {
                let argb = pixels[position - distance];
                pixels[position] = argb;
                position += 1;
                if let Some(cache) = cache.as_mut() {
                    cache[cache_slot(argb)] = argb;
                }
            }
            x += length;
            while x >= width {
                x -= width;
                y += 1;
            }
            if position < total && entropy_image.is_some() {
                group = group_at(x, y);
            }
        } else {
            let index = symbol - LITERAL_CODES - LENGTH_CODES;
            let Some(cache) = cache.as_mut().filter(|cache| index < cache.len()) else {
                return Err(invalid_data(format!(
                    "A lossless WebP colour cache index {index} has no cache behind it."
                )));
            };
            let argb = cache[index];
            pixels[position] = argb;
            position += 1;
            cache[cache_slot(argb)] = argb;
            x += 1;
            if x == width {
                x = 0;
                y += 1;
            }
        }
    }
    if bits.overran() {
        return Err(invalid_data("The lossless WebP data ends early."));
    }
    Ok(pixels)
}

fn read_prefix_value(bits: &mut LosslessBits, prefix: usize) -> Result<i32> {
    if prefix < 4 {
        return Ok(prefix as i32 + 1);
    }
    let extra_bits = (prefix - 2) >> 1;
    let offset = (2 + (prefix & 1)) << extra_bits;
    Ok(offset as i32 + bits.read(extra_bits)? as i32 + 1)
}

fn distance_from_code(code: i32, width: usize) -> i32 {
    if code > MAX_DISTANCE_CODE {
        return code - MAX_DISTANCE_CODE;
    }
    let at = (code as usize - 1) * 2;
    let distance = DISTANCE_MAP[at] as i32 + DISTANCE_MAP[at + 1] as i32 * width as i32;
    distance.max(1)
}

fn add_pixels(left: u32, right: u32) -> u32 {
    let alpha_green = (left & 0xFF00FF00).wrapping_add(right & 0xFF00FF00);
    let red_blue = (left & 0x00FF00FF).wrapping_add(right & 0x00FF00FF);
    alpha_green & 0xFF00FF00 | red_blue & 0x00FF00FF
}

fn apply_inverse(transform: &Transform, mut pixels: Vec<u32>) -> Vec<u32> {
    match transform.kind {
        TransformKind::SubtractGreen => {
            for pixel_slot in pixels.iter_mut() {
                let pixel = *pixel_slot;
                let green = (pixel >> 8) & 0xFF;
                *pixel_slot = pixel & 0xFF00FF00
                    | ((((pixel >> 16) & 0xFF) + green) << 16) & 0xFF0000
                    | ((pixel & 0xFF) + green) & 0xFF;
            }
            pixels
        }
        TransformKind::CrossColor => {
            inverse_cross_colour(transform, &mut pixels);
            pixels
        }
        TransformKind::Predictor => {
            inverse_predictor(transform, &mut pixels);
            pixels
        }
        TransformKind::ColourIndexing => inverse_colour_indexing(transform, &pixels),
    }
}

fn signed_product(factor: i8, colour: i8) -> i32 {
    (factor as i32 * colour as i32) >> 5
}

fn inverse_cross_colour(transform: &Transform, pixels: &mut [u32]) {
    let tiles_wide = divide_up(transform.width, 1 << transform.bits);
    for y in 0..transform.height {
        for x in 0..transform.width {
            let element =
                transform.data[(y >> transform.bits) * tiles_wide + (x >> transform.bits)];
            let green_to_red = (element & 0xFF) as u8 as i8;
            let green_to_blue = ((element >> 8) & 0xFF) as u8 as i8;
            let red_to_blue = ((element >> 16) & 0xFF) as u8 as i8;
            let pixel = pixels[y * transform.width + x];
            let green = ((pixel >> 8) & 0xFF) as u8 as i8;
            let red = (((pixel >> 16) & 0xFF) as i32 + signed_product(green_to_red, green)) & 0xFF;
            let blue = ((pixel & 0xFF) as i32
                + signed_product(green_to_blue, green)
                + signed_product(red_to_blue, red as u8 as i8))
                & 0xFF;
            pixels[y * transform.width + x] = pixel & 0xFF00FF00 | (red as u32) << 16 | blue as u32;
        }
    }
}

fn inverse_colour_indexing(transform: &Transform, packed: &[u32]) -> Vec<u32> {
    let (width, height, pack_bits) = (transform.width, transform.height, transform.bits);
    let mut output = vec![0u32; width * height];
    let packed_width = divide_up(width, 1 << pack_bits);
    let bits_per_pixel = 8 >> pack_bits;
    let mask = (1u32 << bits_per_pixel) - 1;
    let table_size = transform.data.len();
    for y in 0..height {
        for x in 0..width {
            let green = (packed[y * packed_width + (x >> pack_bits)] >> 8) & 0xFF;
            let index =
                ((green >> (bits_per_pixel * (x & ((1 << pack_bits) - 1)))) & mask) as usize;
            output[y * width + x] = if index < table_size {
                transform.data[index]
            } else {
                0
            };
        }
    }
    output
}

fn inverse_predictor(transform: &Transform, pixels: &mut [u32]) {
    let (width, height, bits) = (transform.width, transform.height, transform.bits);
    let tiles_wide = divide_up(width, 1 << bits);
    pixels[0] = add_pixels(pixels[0], OPAQUE_BLACK);
    for x in 1..width {
        pixels[x] = add_pixels(pixels[x], pixels[x - 1]);
    }
    for y in 1..height {
        let row = y * width;
        pixels[row] = add_pixels(pixels[row], pixels[row - width]);
        for x in 1..width {
            let mode = ((transform.data[(y >> bits) * tiles_wide + (x >> bits)] >> 8) & 0xF) as i32;
            let left = pixels[row + x - 1];
            let top = pixels[row + x - width];
            let top_right = pixels[row + x - width + 1];
            let top_left = pixels[row + x - width - 1];
            pixels[row + x] = add_pixels(
                pixels[row + x],
                predict(mode, left, top, top_right, top_left),
            );
        }
    }
}

fn predict(mode: i32, left: u32, top: u32, top_right: u32, top_left: u32) -> u32 {
    match mode {
        1 => left,
        2 => top,
        3 => top_right,
        4 => top_left,
        5 => average(average(left, top_right), top),
        6 => average(left, top_left),
        7 => average(left, top),
        8 => average(top_left, top),
        9 => average(top, top_right),
        10 => average(average(left, top_left), average(top, top_right)),
        11 => select(left, top, top_left),
        12 => clamp_add_subtract_full(left, top, top_left),
        13 => clamp_add_subtract_half(average(left, top), top_left),
        _ => OPAQUE_BLACK,
    }
}

fn average(first: u32, second: u32) -> u32 {
    (first & 0xFEFEFEFE) / 2 + (second & 0xFEFEFEFE) / 2 + (first & second & 0x01010101)
}

fn select(left: u32, top: u32, top_left: u32) -> u32 {
    let mut left_distance = 0i32;
    let mut top_distance = 0i32;
    for shift in [0, 8, 16, 24] {
        let l = ((left >> shift) & 0xFF) as i32;
        let t = ((top >> shift) & 0xFF) as i32;
        let tl = ((top_left >> shift) & 0xFF) as i32;
        left_distance += (t - tl).abs();
        top_distance += (l - tl).abs();
    }
    if left_distance < top_distance {
        left
    } else {
        top
    }
}

fn clamp_add_subtract_full(a: u32, b: u32, c: u32) -> u32 {
    let mut result = 0u32;
    for shift in [0, 8, 16, 24] {
        let value = (((a >> shift) & 0xFF) as i32 + ((b >> shift) & 0xFF) as i32
            - ((c >> shift) & 0xFF) as i32)
            .clamp(0, 255);
        result |= (value as u32) << shift;
    }
    result
}

fn clamp_add_subtract_half(a: u32, b: u32) -> u32 {
    let mut result = 0u32;
    for shift in [0, 8, 16, 24] {
        let first = ((a >> shift) & 0xFF) as i32;
        let second = ((b >> shift) & 0xFF) as i32;
        result |= ((first + (first - second) / 2).clamp(0, 255) as u32) << shift;
    }
    result
}
