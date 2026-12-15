//! LZ4 high compression as the engine writes it: a port of lz4net's LZ4ps.LZ4Codec.Encode32HC (BSD-2-Clause).

pub const DEFAULT_MAX_ATTEMPTS: u32 = 256;

const HASH_SHIFT: u32 = 17;
const HASH_PRIME: u32 = 2_654_435_761;
const MAX_DISTANCE: i64 = 65535;
const MIN_MATCH: i64 = 4;
const LAST_LITERALS: i64 = 5;
const MATCH_FIND_LIMIT: i64 = 12;
const OPTIMAL_MATCH: i64 = 18;

/// The block LZ4Stream writes for one chunk, or None when it would not fit in `output_limit` bytes.
pub fn encode(source: &[u8], output_limit: usize, max_attempts: u32) -> Option<Vec<u8>> {
    if source.is_empty() {
        return None;
    }
    Encoder::new(source, output_limit, max_attempts).compress()
}

struct Encoder<'a> {
    source: &'a [u8],
    end: i64,
    last_literals: i64,
    output: Vec<u8>,
    output_limit: i64,
    max_attempts: u32,
    hash_table: Vec<i64>,
    chain_table: Vec<u16>,
    next_to_update: i64,
}

impl<'a> Encoder<'a> {
    fn new(source: &'a [u8], output_limit: usize, max_attempts: u32) -> Self {
        Self {
            source,
            end: source.len() as i64,
            last_literals: source.len() as i64 - LAST_LITERALS,
            output: Vec::with_capacity(output_limit),
            output_limit: output_limit as i64,
            max_attempts,
            hash_table: vec![0; 1 << (32 - HASH_SHIFT)],
            chain_table: vec![u16::MAX; 65536],
            next_to_update: 1,
        }
    }

    fn byte(&self, position: i64) -> u8 {
        self.source[position as usize]
    }

    fn hash(&self, position: i64) -> usize {
        let at = position as usize;
        let word = u32::from_le_bytes([
            self.source[at],
            self.source[at + 1],
            self.source[at + 2],
            self.source[at + 3],
        ]);
        (word.wrapping_mul(HASH_PRIME) >> HASH_SHIFT) as usize
    }

    fn same_four(&self, first: i64, second: i64) -> bool {
        let (first, second) = (first as usize, second as usize);
        self.source[first..first + 4] == self.source[second..second + 4]
    }

    fn chain(&self, position: i64) -> i64 {
        i64::from(self.chain_table[(position & 0xFFFF) as usize])
    }

    fn insert(&mut self, position: i64) {
        let mut index = self.next_to_update;
        while index < position {
            let slot = self.hash(index);
            self.chain_table[(index & 0xFFFF) as usize] =
                (index - self.hash_table[slot]).min(MAX_DISTANCE) as u16;
            self.hash_table[slot] = index;
            index += 1;
        }
        self.next_to_update = index;
    }

    fn common_length(&self, mut forward: i64, mut backward: i64) -> i64 {
        let start = forward;
        while forward < self.last_literals && self.byte(forward) == self.byte(backward) {
            forward += 1;
            backward += 1;
        }
        forward - start
    }

    fn find_best_match(&mut self, position: i64, matched: &mut i64) -> i64 {
        let mut attempts = self.max_attempts;
        let (mut repeat_length, mut longest, mut repeat_delta) = (0, 0, 0);
        self.insert(position);
        let mut candidate = self.hash_table[self.hash(position)];
        if candidate >= position - 4 {
            if self.same_four(candidate, position) {
                repeat_delta = position - candidate;
                repeat_length = self.common_length(position + 4, candidate + 4) + 4;
                longest = repeat_length;
                *matched = candidate;
            }
            candidate -= self.chain(candidate);
        }
        while candidate >= position - MAX_DISTANCE && attempts != 0 {
            attempts -= 1;
            if self.byte(candidate + longest) == self.byte(position + longest)
                && self.same_four(candidate, position)
            {
                let length = self.common_length(position + 4, candidate + 4) + 4;
                if length > longest {
                    longest = length;
                    *matched = candidate;
                }
            }
            candidate -= self.chain(candidate);
        }
        if repeat_length != 0 {
            let mut index = position;
            let stop = position + repeat_length - 3;
            while index < stop - repeat_delta {
                self.chain_table[(index & 0xFFFF) as usize] = repeat_delta as u16;
                index += 1;
            }
            loop {
                self.chain_table[(index & 0xFFFF) as usize] = repeat_delta as u16;
                let slot = self.hash(index);
                self.hash_table[slot] = index;
                index += 1;
                if index >= stop {
                    break;
                }
            }
            self.next_to_update = stop;
        }
        longest
    }

    fn find_wider_match(
        &mut self,
        position: i64,
        start_limit: i64,
        mut longest: i64,
        matched: &mut i64,
        start: &mut i64,
    ) -> i64 {
        let mut attempts = self.max_attempts;
        let back_reach = position - start_limit;
        self.insert(position);
        let mut candidate = self.hash_table[self.hash(position)];
        while candidate >= position - MAX_DISTANCE && attempts != 0 {
            attempts -= 1;
            if self.byte(start_limit + longest) == self.byte(candidate - back_reach + longest)
                && self.same_four(candidate, position)
            {
                let forward_end = position + 4 + self.common_length(position + 4, candidate + 4);
                let (mut backward, mut begin) = (candidate, position);
                while begin > start_limit
                    && backward > 0
                    && self.byte(begin - 1) == self.byte(backward - 1)
                {
                    begin -= 1;
                    backward -= 1;
                }
                if forward_end - begin > longest {
                    longest = forward_end - begin;
                    *matched = backward;
                    *start = begin;
                }
            }
            candidate -= self.chain(candidate);
        }
        longest
    }

    /// Writes one sequence and moves `position` past it; false when the output would pass its limit.
    fn encode_sequence(
        &mut self,
        position: &mut i64,
        anchor: &mut i64,
        match_length: i64,
        matched: i64,
    ) -> bool {
        let literal_length = *position - *anchor;
        if self.output.len() as i64 + 1 + literal_length + 8 + (literal_length >> 8)
            > self.output_limit
        {
            return false;
        }
        let token = self.output.len();
        if literal_length >= 15 {
            self.output.push(240);
            let mut remaining = literal_length - 15;
            while remaining > 254 {
                self.output.push(255);
                remaining -= 255;
            }
            self.output.push(remaining as u8);
        } else {
            self.output.push((literal_length << 4) as u8);
        }
        self.output
            .extend_from_slice(&self.source[*anchor as usize..*position as usize]);
        let distance = *position - matched;
        self.output.push(distance as u8);
        self.output.push((distance >> 8) as u8);
        let mut remaining = match_length - MIN_MATCH;
        if self.output.len() as i64 + 6 + (literal_length >> 8) > self.output_limit {
            return false;
        }
        if remaining >= 15 {
            self.output[token] += 15;
            remaining -= 15;
            while remaining > 509 {
                self.output.extend_from_slice(&[255, 255]);
                remaining -= 510;
            }
            if remaining > 254 {
                remaining -= 255;
                self.output.push(255);
            }
            self.output.push(remaining as u8);
        } else {
            self.output[token] += remaining as u8;
        }
        *position += match_length;
        *anchor = *position;
        true
    }

    /// The match-selection loop of LZ4_compressHCCtx_32, step for step, then the last literals.
    fn compress(mut self) -> Option<Vec<u8>> {
        let match_limit = self.end - MATCH_FIND_LIMIT;
        let (mut position, mut anchor) = (1, 0);
        let (mut matched, mut start, mut match_position, mut start2, mut match_position2) =
            (0, 0, 0, 0, 0);
        while position < match_limit {
            let mut length = self.find_best_match(position, &mut matched);
            if length == 0 {
                position += 1;
                continue;
            }
            let (mut saved_position, mut saved_match, mut saved_length) =
                (position, matched, length);
            loop {
                let mut length2 = if position + length < match_limit {
                    self.find_wider_match(
                        position + length - 2,
                        position + 1,
                        length,
                        &mut match_position,
                        &mut start,
                    )
                } else {
                    length
                };
                if length2 == length {
                    if !self.encode_sequence(&mut position, &mut anchor, length, matched) {
                        return None;
                    }
                    break;
                }
                if saved_position < position && start < position + saved_length {
                    position = saved_position;
                    matched = saved_match;
                    length = saved_length;
                }
                if start - position < 3 {
                    length = length2;
                    position = start;
                    matched = match_position;
                    continue;
                }
                let mut length3;
                let mut overlaps_third = false;
                loop {
                    if start - position < OPTIMAL_MATCH {
                        let mut new_length = length.min(OPTIMAL_MATCH);
                        if position + new_length > start + length2 - 4 {
                            new_length = start - position + length2 - 4;
                        }
                        let correction = new_length - (start - position);
                        if correction > 0 {
                            start += correction;
                            match_position += correction;
                            length2 -= correction;
                        }
                    }
                    length3 = if start + length2 < match_limit {
                        self.find_wider_match(
                            start + length2 - 3,
                            start,
                            length2,
                            &mut match_position2,
                            &mut start2,
                        )
                    } else {
                        length2
                    };
                    if length3 == length2 {
                        break;
                    }
                    if start2 < position + length + 3 {
                        if start2 < position + length {
                            start = start2;
                            match_position = match_position2;
                            length2 = length3;
                            continue;
                        }
                        overlaps_third = true;
                        break;
                    }
                    if start < position + length {
                        if start - position < 15 {
                            length = length.min(OPTIMAL_MATCH);
                            if position + length > start + length2 - 4 {
                                length = start - position + length2 - 4;
                            }
                            let correction = length - (start - position);
                            if correction > 0 {
                                start += correction;
                                match_position += correction;
                                length2 -= correction;
                            }
                        } else {
                            length = start - position;
                        }
                    }
                    if !self.encode_sequence(&mut position, &mut anchor, length, matched) {
                        return None;
                    }
                    position = start;
                    matched = match_position;
                    length = length2;
                    start = start2;
                    match_position = match_position2;
                    length2 = length3;
                }
                if !overlaps_third {
                    if start < position + length {
                        length = start - position;
                    }
                    if !self.encode_sequence(&mut position, &mut anchor, length, matched) {
                        return None;
                    }
                    position = start;
                    if !self.encode_sequence(&mut position, &mut anchor, length2, match_position) {
                        return None;
                    }
                    break;
                }
                if start < position + length {
                    let overlap = position + length - start;
                    start += overlap;
                    match_position += overlap;
                    length2 -= overlap;
                    if length2 < 4 {
                        start = start2;
                        match_position = match_position2;
                        length2 = length3;
                    }
                }
                if !self.encode_sequence(&mut position, &mut anchor, length, matched) {
                    return None;
                }
                position = start2;
                matched = match_position2;
                length = length3;
                saved_position = start;
                saved_match = match_position;
                saved_length = length2;
            }
        }
        let last_length = self.end - anchor;
        if self.output.len() as i64 + last_length + 1 + (last_length + 255 - 15) / 255
            > self.output_limit
        {
            return None;
        }
        if last_length >= 15 {
            self.output.push(240);
            let mut remaining = last_length - 15;
            while remaining > 254 {
                self.output.push(255);
                remaining -= 255;
            }
            self.output.push(remaining as u8);
        } else {
            self.output.push((last_length << 4) as u8);
        }
        self.output
            .extend_from_slice(&self.source[anchor as usize..]);
        Some(self.output)
    }
}
