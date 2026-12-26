use std::fmt;

use crate::error::{invalid_data, Result};

// System.DateTime in UTC: 100 ns ticks from 0001-01-01T00:00:00Z.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub struct UtcDateTime {
    ticks: i64,
}

const TICKS_PER_SECOND: i64 = 10_000_000;
const TICKS_PER_MILLISECOND: i64 = 10_000;
const TICKS_PER_DAY: i64 = 86_400 * TICKS_PER_SECOND;
const UNIX_EPOCH_TICKS: i64 = 621_355_968_000_000_000;
const MAX_TICKS: i64 = 3_155_378_975_999_999_999;
const DAYS_FROM_YEAR_ONE_TO_UNIX_EPOCH: i64 = 719_162;
const FRACTION_DIGITS: usize = 7;

impl UtcDateTime {
    pub fn from_ticks(ticks: i64) -> Result<Self> {
        if !(0..=MAX_TICKS).contains(&ticks) {
            return Err(invalid_data(format!(
                "{ticks} ticks are outside the range of DateTime."
            )));
        }
        Ok(Self { ticks })
    }

    pub fn ticks(self) -> i64 {
        self.ticks
    }

    // DateTime.UnixEpoch.AddMilliseconds, as Newtonsoft's BSON reader builds a date.
    pub fn from_unix_milliseconds(milliseconds: i64) -> Result<Self> {
        milliseconds
            .checked_mul(TICKS_PER_MILLISECOND)
            .and_then(|offset| offset.checked_add(UNIX_EPOCH_TICKS))
            .ok_or_else(|| {
                invalid_data(format!(
                    "BSON date {milliseconds} ms is outside the range of DateTime."
                ))
            })
            .and_then(Self::from_ticks)
    }

    // TimeSpan.TotalMilliseconds divides ticks as a double, so far dates round as the engine's do.
    pub fn to_unix_milliseconds(self) -> i64 {
        let since = self.ticks - UNIX_EPOCH_TICKS;
        let rounded = (since as f64 / TICKS_PER_MILLISECOND as f64) as i64;
        // The double rounds the last tick of year 9999 up into a date nothing reads.
        if rounded <= (MAX_TICKS - UNIX_EPOCH_TICKS) / TICKS_PER_MILLISECOND {
            rounded
        } else {
            since.div_euclid(TICKS_PER_MILLISECOND)
        }
    }

    pub fn from_civil(
        year: i64,
        month: i64,
        day: i64,
        seconds_of_day: i64,
        fraction_ticks: i64,
    ) -> Result<Self> {
        let days = days_from_civil(year, month, day) + DAYS_FROM_YEAR_ONE_TO_UNIX_EPOCH;
        let ticks = days
            .checked_mul(TICKS_PER_DAY)
            .and_then(|ticks| ticks.checked_add(seconds_of_day * TICKS_PER_SECOND + fraction_ticks))
            .ok_or_else(|| invalid_data("Date is outside the range of DateTime."))?;
        Self::from_ticks(ticks)
    }

    // A date, an optional time, and after a time an optional zone. A time with no zone is UTC.
    pub fn parse_iso8601(text: &str) -> Result<Self> {
        let failure = || invalid_data(format!("'{text}' is not an ISO 8601 date and time."));
        let bytes = text.as_bytes();
        let digits = |range: std::ops::Range<usize>| -> Option<i64> {
            let slice = bytes.get(range)?;
            slice.iter().all(u8::is_ascii_digit).then(|| {
                slice
                    .iter()
                    .fold(0, |value, digit| value * 10 + i64::from(digit - b'0'))
            })
        };
        let has_time = bytes.len() > 10;
        let has_seconds = bytes.get(16) == Some(&b':');
        let separators_hold = bytes.len() >= 10
            && bytes[4] == b'-'
            && bytes[7] == b'-'
            && (!has_time || (bytes.len() >= 16 && bytes[10] == b'T' && bytes[13] == b':'));
        if !separators_hold {
            return Err(failure());
        }
        let (year, month, day) = (
            digits(0..4).ok_or_else(failure)?,
            digits(5..7).ok_or_else(failure)?,
            digits(8..10).ok_or_else(failure)?,
        );
        let time_part = |present: bool, range: std::ops::Range<usize>| {
            if present {
                digits(range).ok_or_else(failure)
            } else {
                Ok(0)
            }
        };
        let (hour, minute, second) = (
            time_part(has_time, 11..13)?,
            time_part(has_time, 14..16)?,
            time_part(has_seconds, 17..19)?,
        );
        if !(1..=12).contains(&month)
            || day < 1
            || day > days_in_month(year, month)
            || hour > 23
            || minute > 59
            || second > 59
        {
            return Err(failure());
        }

        let mut position = match (has_time, has_seconds) {
            (false, _) => 10,
            (true, false) => 16,
            (true, true) => 19,
        };
        let mut fraction_ticks = 0;
        if has_seconds && bytes.get(position) == Some(&b'.') {
            let start = position + 1;
            let end = start
                + bytes[start..]
                    .iter()
                    .take_while(|byte| byte.is_ascii_digit())
                    .count();
            if end == start || end - start > FRACTION_DIGITS {
                return Err(failure());
            }
            let fraction = digits(start..end).ok_or_else(failure)?;
            fraction_ticks = fraction * 10i64.pow((FRACTION_DIGITS - (end - start)) as u32);
            position = end;
        }

        let offset_seconds = match &bytes[position..] {
            [] => 0,
            [b'Z'] if has_time => 0,
            [sign @ (b'+' | b'-'), rest @ ..] if has_time && rest.len() == 5 && rest[2] == b':' => {
                let offset_start = position + 1;
                let hours = digits(offset_start..offset_start + 2).ok_or_else(failure)?;
                let minutes = digits(offset_start + 3..offset_start + 5).ok_or_else(failure)?;
                if hours > 14 || minutes > 59 {
                    return Err(failure());
                }
                let magnitude = hours * 3600 + minutes * 60;
                if *sign == b'+' {
                    magnitude
                } else {
                    -magnitude
                }
            }
            _ => return Err(failure()),
        };
        if year < 1 {
            return Err(failure());
        }
        Self::from_civil(
            year,
            month,
            day,
            hour * 3600 + minute * 60 + second - offset_seconds,
            fraction_ticks,
        )
        .map_err(|_| invalid_data(format!("'{text}' is outside the range of DateTime.")))
    }
}

// DateTime.ToString("O") of a UTC time: seven fraction digits and a Z.
impl fmt::Display for UtcDateTime {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        let days = self.ticks.div_euclid(TICKS_PER_DAY);
        let time_of_day = self.ticks.rem_euclid(TICKS_PER_DAY);
        let (year, month, day) = civil_from_days(days - DAYS_FROM_YEAR_ONE_TO_UNIX_EPOCH);
        let seconds = time_of_day / TICKS_PER_SECOND;
        write!(
            formatter,
            "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}.{:07}Z",
            seconds / 3600,
            seconds / 60 % 60,
            seconds % 60,
            time_of_day % TICKS_PER_SECOND
        )
    }
}

fn is_leap_year(year: i64) -> bool {
    year % 4 == 0 && (year % 100 != 0 || year % 400 == 0)
}

fn days_in_month(year: i64, month: i64) -> i64 {
    match month {
        2 if is_leap_year(year) => 29,
        2 => 28,
        4 | 6 | 9 | 11 => 30,
        _ => 31,
    }
}

// Howard Hinnant's days_from_civil and civil_from_days, counted from 1970-01-01.
fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
    let shifted_year = if month <= 2 { year - 1 } else { year };
    let era = shifted_year.div_euclid(400);
    let year_of_era = shifted_year - era * 400;
    let day_of_year = (153 * (if month > 2 { month - 3 } else { month + 9 }) + 2) / 5 + day - 1;
    let day_of_era = year_of_era * 365 + year_of_era / 4 - year_of_era / 100 + day_of_year;
    era * 146_097 + day_of_era - 719_468
}

fn civil_from_days(days: i64) -> (i64, i64, i64) {
    let shifted = days + 719_468;
    let era = shifted.div_euclid(146_097);
    let day_of_era = shifted - era * 146_097;
    let year_of_era =
        (day_of_era - day_of_era / 1460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let month_index = (5 * day_of_year + 2) / 153;
    let day = day_of_year - (153 * month_index + 2) / 5 + 1;
    let month = if month_index < 10 {
        month_index + 3
    } else {
        month_index - 9
    };
    let year = year_of_era + era * 400 + i64::from(month <= 2);
    (year, month, day)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn formats_and_parses_the_round_trip_text() {
        let parsed = UtcDateTime::parse_iso8601("2026-06-24T17:26:06.3260000Z").unwrap();
        assert_eq!("2026-06-24T17:26:06.3260000Z", parsed.to_string());
        assert_eq!(1_782_321_966_326, parsed.to_unix_milliseconds());
        assert_eq!(
            parsed,
            UtcDateTime::from_unix_milliseconds(1_782_321_966_326).unwrap()
        );
        assert_eq!(
            parsed,
            UtcDateTime::parse_iso8601("2026-06-24T19:26:06.326+02:00").unwrap()
        );
        assert_eq!(
            "0001-01-01T00:00:00.0000000Z",
            UtcDateTime::from_ticks(0).unwrap().to_string()
        );
        assert_eq!(
            "9999-12-31T23:59:59.9999999Z",
            UtcDateTime::from_ticks(MAX_TICKS).unwrap().to_string()
        );
    }

    #[test]
    fn refuses_impossible_dates() {
        for text in [
            "2026-02-29T00:00:00Z",
            "2026-13-01T00:00:00Z",
            "2026-01-01T00:00:00.12345678Z",
            "2026-01-01 00:00:00",
            "2026-01-01Z",
            "0001-01-01T00:00:00+01:00",
        ] {
            assert!(UtcDateTime::parse_iso8601(text).is_err(), "{text}");
        }
    }
}
