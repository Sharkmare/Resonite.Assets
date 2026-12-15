//! IEEE binary16 by bits, rounding to nearest even as .NET's (Half) cast does.

pub fn from_f32(value: f32) -> u16 {
    let bits = value.to_bits();
    let sign = ((bits >> 16) & 0x8000) as u16;
    let exponent = ((bits >> 23) & 0xff) as i32;
    let mantissa = bits & 0x7f_ffff;
    if exponent == 0xff {
        return if mantissa == 0 {
            sign | 0x7c00
        } else {
            sign | 0x7e00 | (mantissa >> 13) as u16
        };
    }
    let half_exponent = exponent - 127 + 15;
    if half_exponent >= 0x1f {
        return sign | 0x7c00;
    }
    let (kept, remainder, halfway) = if half_exponent <= 0 {
        let shift = (14 - half_exponent) as u32;
        if shift > 24 {
            return sign;
        }
        let full = mantissa | 0x80_0000;
        (full >> shift, full & ((1 << shift) - 1), 1 << (shift - 1))
    } else {
        (
            ((half_exponent as u32) << 10) | (mantissa >> 13),
            mantissa & 0x1fff,
            0x1000,
        )
    };
    let rounds_up = remainder > halfway || (remainder == halfway && kept & 1 == 1);
    sign | (kept + u32::from(rounds_up)) as u16
}

pub fn to_f32(half: u16) -> f32 {
    let sign = u32::from(half & 0x8000) << 16;
    let exponent = u32::from((half >> 10) & 0x1f);
    let mantissa = u32::from(half & 0x3ff);
    match exponent {
        0 => {
            let magnitude = mantissa as f32 * (1.0 / 16_777_216.0);
            f32::from_bits(sign | magnitude.to_bits())
        }
        0x1f if mantissa == 0 => f32::from_bits(sign | 0x7f80_0000),
        // .NET makes every NaN quiet as it widens it, keeping the sign and payload.
        0x1f => f32::from_bits(sign | 0x7fc0_0000 | (mantissa << 13)),
        _ => f32::from_bits(sign | ((exponent + 112) << 23) | (mantissa << 13)),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_half_survives_the_round_trip() {
        for bits in 0..=u16::MAX {
            let value = to_f32(bits);
            if value.is_nan() {
                assert!(to_f32(from_f32(value)).is_nan());
            } else {
                assert_eq!(from_f32(value), bits, "{bits:#06x}");
            }
        }
    }

    #[test]
    fn ties_round_to_even() {
        assert_eq!(from_f32(1.0 + 1.0 / 2048.0), 0x3c00);
        assert_eq!(from_f32(1.0 + 3.0 / 2048.0), 0x3c02);
        assert_eq!(from_f32(65520.0), 0x7c00);
        assert_eq!(from_f32(65519.0), 0x7bff);
        assert_eq!(from_f32(f32::from_bits(0x3300_0000)), 0);
        assert_eq!(from_f32(f32::from_bits(0x3300_0001)), 1);
    }
}
