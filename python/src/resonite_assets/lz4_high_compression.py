"""LZ4 high compression as the engine writes it: a port of lz4net's LZ4ps.LZ4Codec.Encode32HC (BSD-2-Clause)."""

from __future__ import annotations

HASH_SHIFT = 17
HASH_PRIME = 2654435761
DEFAULT_MAX_ATTEMPTS = 256
MAX_DISTANCE = 65535
MIN_MATCH = 4
LAST_LITERALS = 5
MATCH_FIND_LIMIT = 12
OPTIMAL_MATCH = 18


def _hash(source, position):
    word = source[position] | source[position + 1] << 8 | source[position + 2] << 16 | source[position + 3] << 24
    return ((word * HASH_PRIME) & 0xFFFFFFFF) >> HASH_SHIFT


class _Encoder:
    def __init__(self, source, output_limit, max_attempts):
        self.source = source
        self.end = len(source)
        self.last_literals = self.end - LAST_LITERALS
        self.output = bytearray()
        self.output_limit = output_limit
        self.max_attempts = max_attempts
        self.hash_table = [0] * (1 << (32 - HASH_SHIFT))
        self.chain_table = [0xFFFF] * 65536
        self.next_to_update = 1

    def insert(self, position):
        hash_table, chain_table, source = self.hash_table, self.chain_table, self.source
        index = self.next_to_update
        while index < position:
            slot = _hash(source, index)
            chain_table[index & 0xFFFF] = min(index - hash_table[slot], MAX_DISTANCE)
            hash_table[slot] = index
            index += 1
        self.next_to_update = index

    def common_length(self, forward, backward):
        source, limit = self.source, self.last_literals
        start = forward
        while forward < limit and source[forward] == source[backward]:
            forward += 1
            backward += 1
        return forward - start

    def find_best_match(self, position):
        source, chain_table = self.source, self.chain_table
        attempts = self.max_attempts
        repeat_length = longest = 0
        repeat_delta = 0
        match = 0
        self.insert(position)
        candidate = self.hash_table[_hash(source, position)]
        if candidate >= position - 4:
            if source[candidate:candidate + 4] == source[position:position + 4]:
                repeat_delta = position - candidate
                repeat_length = longest = self.common_length(position + 4, candidate + 4) + 4
                match = candidate
            candidate -= chain_table[candidate & 0xFFFF]
        while candidate >= position - MAX_DISTANCE and attempts:
            attempts -= 1
            if source[candidate + longest] == source[position + longest] and source[candidate:candidate + 4] == source[position:position + 4]:
                length = self.common_length(position + 4, candidate + 4) + 4
                if length > longest:
                    longest = length
                    match = candidate
            candidate -= chain_table[candidate & 0xFFFF]
        if repeat_length:
            index = position
            stop = position + repeat_length - 3
            while index < stop - repeat_delta:
                chain_table[index & 0xFFFF] = repeat_delta
                index += 1
            while True:
                chain_table[index & 0xFFFF] = repeat_delta
                self.hash_table[_hash(source, index)] = index
                index += 1
                if index >= stop:
                    break
            self.next_to_update = stop
        return longest, match

    def find_wider_match(self, position, start_limit, longest, match, start):
        source, chain_table = self.source, self.chain_table
        attempts = self.max_attempts
        back_reach = position - start_limit
        self.insert(position)
        candidate = self.hash_table[_hash(source, position)]
        while candidate >= position - MAX_DISTANCE and attempts:
            attempts -= 1
            if source[start_limit + longest] == source[candidate - back_reach + longest] and source[candidate:candidate + 4] == source[position:position + 4]:
                forward_end = position + 4 + self.common_length(position + 4, candidate + 4)
                backward = candidate
                begin = position
                while begin > start_limit and backward > 0 and source[begin - 1] == source[backward - 1]:
                    begin -= 1
                    backward -= 1
                if forward_end - begin > longest:
                    longest = forward_end - begin
                    match = backward
                    start = begin
            candidate -= chain_table[candidate & 0xFFFF]
        return longest, match, start

    def encode_sequence(self, position, anchor, match_length, match):
        """Returns the new position, or None when the output would pass its limit."""
        output = self.output
        literal_length = position - anchor
        if len(output) + 1 + literal_length + 8 + (literal_length >> 8) > self.output_limit:
            return None
        token_index = len(output)
        if literal_length >= 15:
            output.append(240)
            remaining = literal_length - 15
            while remaining > 254:
                output.append(255)
                remaining -= 255
            output.append(remaining)
        else:
            output.append(literal_length << 4)
        output += self.source[anchor:position]
        distance = position - match
        output.append(distance & 0xFF)
        output.append(distance >> 8)
        remaining = match_length - MIN_MATCH
        if len(output) + 6 + (literal_length >> 8) > self.output_limit:
            return None
        if remaining >= 15:
            output[token_index] += 15
            remaining -= 15
            while remaining > 509:
                output.append(255)
                output.append(255)
                remaining -= 510
            if remaining > 254:
                remaining -= 255
                output.append(255)
            output.append(remaining)
        else:
            output[token_index] += remaining
        return position + match_length

    def compress(self):
        end = self.end
        match_limit = end - MATCH_FIND_LIMIT
        position = 1
        anchor = 0
        match = start = match_position = start2 = match_position2 = 0
        while position < match_limit:
            length, found = self.find_best_match(position)
            if length == 0:
                position += 1
                continue
            match = found
            saved_position, saved_match, saved_length = position, match, length
            while True:
                if position + length < match_limit:
                    length2, match_position, start = self.find_wider_match(position + length - 2, position + 1, length, match_position, start)
                else:
                    length2 = length
                if length2 == length:
                    position = self.encode_sequence(position, anchor, length, match)
                    if position is None:
                        return None
                    anchor = position
                    break
                if saved_position < position and start < position + saved_length:
                    position, match, length = saved_position, saved_match, saved_length
                if start - position < 3:
                    length, position, match = length2, start, match_position
                    continue
                jumped_to_overlap = False
                while True:
                    if start - position < OPTIMAL_MATCH:
                        new_length = min(length, OPTIMAL_MATCH)
                        if position + new_length > start + length2 - 4:
                            new_length = start - position + length2 - 4
                        correction = new_length - (start - position)
                        if correction > 0:
                            start += correction
                            match_position += correction
                            length2 -= correction
                    if start + length2 < match_limit:
                        length3, match_position2, start2 = self.find_wider_match(start + length2 - 3, start, length2, match_position2, start2)
                    else:
                        length3 = length2
                    if length3 == length2:
                        break
                    if start2 < position + length + 3:
                        if start2 < position + length:
                            start, match_position, length2 = start2, match_position2, length3
                            continue
                        jumped_to_overlap = True
                        break
                    if start < position + length:
                        if start - position < 15:
                            if length > OPTIMAL_MATCH:
                                length = OPTIMAL_MATCH
                            if position + length > start + length2 - 4:
                                length = start - position + length2 - 4
                            correction = length - (start - position)
                            if correction > 0:
                                start += correction
                                match_position += correction
                                length2 -= correction
                        else:
                            length = start - position
                    position = self.encode_sequence(position, anchor, length, match)
                    if position is None:
                        return None
                    anchor = position
                    position, match, length = start, match_position, length2
                    start, match_position, length2 = start2, match_position2, length3
                if not jumped_to_overlap:
                    if start < position + length:
                        length = start - position
                    position = self.encode_sequence(position, anchor, length, match)
                    if position is None:
                        return None
                    anchor = position
                    position = start
                    position = self.encode_sequence(position, anchor, length2, match_position)
                    if position is None:
                        return None
                    anchor = position
                    break
                if start < position + length:
                    overlap = position + length - start
                    start += overlap
                    match_position += overlap
                    length2 -= overlap
                    if length2 < 4:
                        start, match_position, length2 = start2, match_position2, length3
                position = self.encode_sequence(position, anchor, length, match)
                if position is None:
                    return None
                anchor = position
                position, match, length = start2, match_position2, length3
                saved_position, saved_match, saved_length = start, match_position, length2
        literal_length = end - anchor
        if len(self.output) + literal_length + 1 + (literal_length + 255 - 15) // 255 > self.output_limit:
            return None
        if literal_length >= 15:
            self.output.append(240)
            remaining = literal_length - 15
            while remaining > 254:
                self.output.append(255)
                remaining -= 255
            self.output.append(remaining)
        else:
            self.output.append(literal_length << 4)
        self.output += self.source[anchor:end]
        return bytes(self.output)


def encode(source: bytes, output_limit: int, max_attempts: int = DEFAULT_MAX_ATTEMPTS) -> bytes | None:
    """The block LZ4Stream writes for one chunk, or None when it would not fit in output_limit bytes."""
    if not source:
        return None
    return _Encoder(bytes(source), output_limit, max_attempts).compress()

