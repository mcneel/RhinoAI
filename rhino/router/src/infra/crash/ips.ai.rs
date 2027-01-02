use serde::Deserialize;
use serde::de::IgnoredAny;

use crate::domain::crash::{CrashFacts, CrashFormat, CrashParseError};
use crate::domain::ids::{Pid, UnixMillis};

#[derive(Deserialize)]
struct Body {
    pid: Option<i64>,
    #[serde(rename = "captureTime")]
    capture_time: Option<String>,
}

pub fn parse(bytes: &[u8]) -> Result<CrashFacts, CrashParseError> {
    let mut lines = bytes.splitn(2, |&byte| byte == b'\n');
    let header = lines.next().unwrap_or_default();
    let body = lines.next().ok_or_else(|| problem("no line break after the header".to_owned()))?;
    json_object::<IgnoredAny>(header, "header")?;
    let body: Body = json_object(body, "body")?;
    Ok(CrashFacts { pid: body.pid.and_then(|raw| Pid::from_i64(raw).ok()), captured_at: body.capture_time.as_deref().and_then(capture_time) })
}

fn json_object<'a, T: Deserialize<'a>>(json: &'a [u8], part: &str) -> Result<T, CrashParseError> {
    if json.trim_ascii_start().first() != Some(&b'{') {
        return Err(problem(format!("the {part} is not a JSON object")));
    }
    serde_json::from_slice(json).map_err(|error| problem(format!("the {part} is not valid JSON: {error}")))
}

fn problem(detail: String) -> CrashParseError {
    CrashParseError { format: CrashFormat::Ips, detail }
}

// ReportCrash writes captureTime as "2026-12-18 18:29:23.8442 -0500"; without an offset the local time is unknowable.
fn capture_time(text: &str) -> Option<UnixMillis> {
    let [date, time, offset] = fields(text, ' ')?;
    let [year, month, day] = fields(date, '-')?;
    let (clock, fraction) = match time.split_once('.') {
        Some((clock, fraction)) => (clock, Some(fraction)),
        None => (time, None),
    };
    let [hour, minute, second] = fields(clock, ':')?;
    let (year, month, day) = (number(year, 4)?, number(month, 2)?, number(day, 2)?);
    let (hour, minute, second) = (number(hour, 2)?, number(minute, 2)?, number(second, 2)?);
    let millis = fraction.map_or(Some(0), millis)?;
    let (sign, offset) = match offset.split_at_checked(1)? {
        ("+", digits) => (1, number(digits, 4)?),
        ("-", digits) => (-1, number(digits, 4)?),
        _ => return None,
    };
    let (offset_hours, offset_minutes) = (offset / 100, offset % 100);
    let valid = (1..=12).contains(&month)
        && (1..=days_in_month(year, month)).contains(&day)
        && hour < 24
        && minute < 60
        && second < 60
        && offset_hours < 24
        && offset_minutes < 60;
    if !valid {
        return None;
    }
    let local = days_from_civil(year, month, day) * 86_400 + hour * 3_600 + minute * 60 + second;
    let utc = local - sign * (offset_hours * 3_600 + offset_minutes * 60);
    Some(UnixMillis::from_raw(utc * 1_000 + millis))
}

fn fields<const N: usize>(text: &str, separator: char) -> Option<[&str; N]> {
    text.splitn(N + 1, separator).collect::<Vec<_>>().try_into().ok()
}

fn number(text: &str, width: usize) -> Option<i64> {
    if text.len() != width || !text.bytes().all(|byte| byte.is_ascii_digit()) {
        return None;
    }
    text.parse().ok()
}

fn millis(fraction: &str) -> Option<i64> {
    if fraction.is_empty() || !fraction.bytes().all(|byte| byte.is_ascii_digit()) {
        return None;
    }
    Some(fraction.bytes().chain([b'0'; 3]).take(3).fold(0, |total, digit| total * 10 + i64::from(digit - b'0')))
}

fn days_in_month(year: i64, month: i64) -> i64 {
    match month {
        4 | 6 | 9 | 11 => 30,
        2 if year % 4 == 0 && (year % 100 != 0 || year % 400 == 0) => 29,
        2 => 28,
        _ => 31,
    }
}

fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
    let year = if month <= 2 { year - 1 } else { year };
    let era = year.div_euclid(400);
    let year_of_era = year.rem_euclid(400);
    let day_of_year = (153 * ((month + 9) % 12) + 2) / 5 + day - 1;
    let day_of_era = year_of_era * 365 + year_of_era / 4 - year_of_era / 100 + day_of_year;
    era * 146_097 + day_of_era - 719_468
}
