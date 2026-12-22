use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::json;

use super::error::{Context, RigResult};
use super::home::Home;

static SERIAL: AtomicU64 = AtomicU64::new(0);

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Notice {
    Announcement,
    Departure,
}

impl Notice {
    fn extension(self) -> &'static str {
        match self {
            Notice::Announcement => "json",
            Notice::Departure => "gone",
        }
    }
}

pub fn notice_path(listeners: &Path, notice: Notice, pid: u32, port: u16) -> PathBuf {
    listeners.join(format!("{pid}-{port}.{}", notice.extension()))
}

pub fn write_notice(listeners: &Path, notice: Notice, pid: u32, port: u16, version: &str) -> RigResult<PathBuf> {
    let path = notice_path(listeners, notice, pid, port);
    let body = json!({"v": 1, "pid": pid, "port": port, "version": version}).to_string();
    write_atomically(&path, body.as_bytes())?;
    Ok(path)
}

pub fn unique_suffix() -> String {
    format!("{}-{}", std::process::id(), SERIAL.fetch_add(1, Ordering::Relaxed))
}

pub fn write_atomically(path: &Path, bytes: &[u8]) -> RigResult<()> {
    let mut staging = path.as_os_str().to_owned();
    staging.push(format!(".{}.tmp", unique_suffix()));
    fs::write(&staging, bytes).context(format!("write {}", path.display()))?;
    fs::rename(&staging, path).context(format!("move {} into place", path.display()))
}

pub fn announce(home: &Home, pid: u32, port: u16, version: &str) -> RigResult<PathBuf> {
    write_notice(&home.listeners(), Notice::Announcement, pid, port, version)
}

pub fn depart(home: &Home, pid: u32, port: u16, version: &str) -> RigResult<PathBuf> {
    write_notice(&home.listeners(), Notice::Departure, pid, port, version)
}

pub fn garbage(home: &Home, name: &str, contents: &[u8]) -> RigResult<PathBuf> {
    let path = home.listeners().join(name);
    fs::write(&path, contents).context(format!("write {}", path.display()))?;
    Ok(path)
}

pub fn listener_file_names(home: &Home) -> RigResult<Vec<String>> {
    let dir = home.listeners();
    let mut names = Vec::new();
    for item in fs::read_dir(&dir).context(format!("list {}", dir.display()))? {
        names.push(item?.file_name().to_string_lossy().into_owned());
    }
    names.sort();
    Ok(names)
}

pub fn crash_report(home: &Home, pid: u32, captured: SystemTime) -> RigResult<PathBuf> {
    let time = UtcTime::of(captured)?;
    let dir = home.crash_reports();
    fs::create_dir_all(&dir).context(format!("create {}", dir.display()))?;
    let path = dir.join(format!("Rhinoceros-{}-{}.ips", time.file_stamp(), pid));
    let header = json!({
        "app_name": "Rhinoceros",
        "timestamp": format!("{}.00 +0000", time.date_time()),
        "app_version": "8.40",
        "bug_type": "309",
        "name": "Rhinoceros",
        "incident_id": format!("00000000-0000-0000-0000-{pid:012}"),
    });
    let body = json!({
        "uptime": 100,
        "procName": "Rhinoceros",
        "pid": pid,
        "parentPid": 1,
        "captureTime": format!("{}.{:04} +0000", time.date_time(), time.millis * 10),
        "exception": {"type": "EXC_CRASH", "signal": "SIGABRT"},
        "bug_type": "309",
    });
    let text = format!("{header}\n{}", serde_json::to_string_pretty(&body)?);
    fs::write(&path, text).context(format!("write {}", path.display()))?;
    Ok(path)
}

struct UtcTime {
    year: i64,
    month: i64,
    day: i64,
    hour: i64,
    minute: i64,
    second: i64,
    millis: u32,
}

impl UtcTime {
    fn of(time: SystemTime) -> RigResult<UtcTime> {
        let since = time.duration_since(UNIX_EPOCH).context("a time before 1970")?;
        let seconds = i64::try_from(since.as_secs()).context("a time too far in the future")?;
        let (days, of_day) = (seconds.div_euclid(86_400), seconds.rem_euclid(86_400));
        let (year, month, day) = civil_from_days(days);
        Ok(UtcTime { year, month, day, hour: of_day / 3_600, minute: of_day % 3_600 / 60, second: of_day % 60, millis: since.subsec_millis() })
    }

    fn date_time(&self) -> String {
        format!("{:04}-{:02}-{:02} {:02}:{:02}:{:02}", self.year, self.month, self.day, self.hour, self.minute, self.second)
    }

    fn file_stamp(&self) -> String {
        format!("{:04}-{:02}-{:02}-{:02}{:02}{:02}", self.year, self.month, self.day, self.hour, self.minute, self.second)
    }
}

fn civil_from_days(days: i64) -> (i64, i64, i64) {
    let shifted = days + 719_468;
    let era = shifted.div_euclid(146_097);
    let day_of_era = shifted.rem_euclid(146_097);
    let year_of_era = (day_of_era - day_of_era / 1_460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let month_index = (5 * day_of_year + 2) / 153;
    let day = day_of_year - (153 * month_index + 2) / 5 + 1;
    let month = if month_index < 10 { month_index + 3 } else { month_index - 9 };
    let year = year_of_era + era * 400 + i64::from(month <= 2);
    (year, month, day)
}
