#[path = "ips.ai.rs"]
pub mod ips;
#[path = "minidump.ai.rs"]
pub mod minidump;

use std::fs::{self, DirEntry, File};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::sync::{Arc, OnceLock};
use std::time::{Duration, Instant};

use crate::cancel::{CancelToken, deadline_after};
use crate::domain::crash::{CrashFacts, CrashFormat, CrashReport};
use crate::domain::ids::{Pid, UnixMillis};
use crate::infra::platform::KnownDirs;

const POLL_INTERVAL: Duration = Duration::from_millis(250);
const IPS_READ_LIMIT: u64 = 8 << 20;
// Rhino's dumps run to 100 MB, but the header, stream directory and MiscInfo stream sit in the first few KB.
const DUMP_READ_LIMIT: u64 = 1 << 20;
const RHINO_CRASH_FOLDERS: [&str; 3] = ["Crash Reports", "CrashDumps", "Crashes"];

#[derive(Clone, PartialEq, Eq, Debug, Default)]
pub struct CrashDirs {
    pub mac_diagnostic_reports: Vec<PathBuf>,
    pub windows_desktops: Vec<PathBuf>,
    pub windows_dump_roots: Vec<PathBuf>,
}

impl CrashDirs {
    pub fn from_known(known: &KnownDirs) -> CrashDirs {
        if cfg!(target_os = "macos") {
            let reports = known.home.as_ref().map(|home| home.join("Library").join("Logs").join("DiagnosticReports"));
            CrashDirs { mac_diagnostic_reports: reports.into_iter().collect(), ..CrashDirs::default() }
        } else if cfg!(windows) {
            let profile_desktop = known.home.as_ref().map(|home| home.join("Desktop"));
            let mut windows_desktops: Vec<PathBuf> = known.desktop.iter().cloned().chain(profile_desktop).collect();
            windows_desktops.dedup();
            CrashDirs { windows_desktops, windows_dump_roots: known.local_app_data.iter().cloned().collect(), ..CrashDirs::default() }
        } else {
            CrashDirs::default()
        }
    }

    fn places(&self) -> Vec<(PathBuf, ReportKind)> {
        let mut places: Vec<(PathBuf, ReportKind)> = Vec::new();
        places.extend(self.mac_diagnostic_reports.iter().map(|dir| (dir.clone(), ReportKind::MacReport)));
        // Rhino's crash handler writes <Desktop>\RhinoCrashDump.dmp before it exits; RhinoDotNetCrash.txt carries no pid, so it is never attributable.
        places.extend(self.windows_desktops.iter().map(|dir| (dir.clone(), ReportKind::DesktopDump)));
        for root in &self.windows_dump_roots {
            for version in subdirectories(&root.join("McNeel").join("Rhinoceros")) {
                places.extend(RHINO_CRASH_FOLDERS.map(|folder| (version.join(folder), ReportKind::RhinoFolderDump)));
            }
            places.push((root.join("CrashDumps"), ReportKind::WerDump));
        }
        places
    }
}

#[derive(Clone, Debug)]
pub struct CrashFinder {
    known: fn() -> KnownDirs,
    dirs: Arc<OnceLock<CrashDirs>>,
}

impl CrashFinder {
    // The folders are looked up on first use: on Windows that loads shell32 and user32, after which logoff and shutdown console events stop arriving.
    pub fn new(known: fn() -> KnownDirs) -> CrashFinder {
        CrashFinder { known, dirs: Arc::new(OnceLock::new()) }
    }

    pub fn find(&self, pid: Pid, since: UnixMillis, wait: Duration, cancel: &CancelToken) -> Option<CrashReport> {
        let dirs = self.dirs.get_or_init(|| CrashDirs::from_known(&(self.known)()));
        if *dirs == CrashDirs::default() {
            return None;
        }
        let deadline = deadline_after(wait);
        loop {
            cancel.check().ok()?;
            if let Some(report) = dirs.places().into_iter().find_map(|(dir, kind)| report_in(&dir, kind, pid, since)) {
                return Some(report);
            }
            if Instant::now() >= deadline {
                return None;
            }
            cancel.sleep_until(deadline.min(deadline_after(POLL_INTERVAL))).ok()?;
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum ReportKind {
    MacReport,
    DesktopDump,
    RhinoFolderDump,
    WerDump,
}

impl ReportKind {
    fn matches(self, file_name: &str) -> bool {
        match self {
            ReportKind::MacReport => strip_ignore_case(file_name, "Rhinoceros-", ".ips").is_some(),
            ReportKind::DesktopDump => file_name.eq_ignore_ascii_case("RhinoCrashDump.dmp"),
            ReportKind::RhinoFolderDump => strip_ignore_case(file_name, "", ".dmp").is_some(),
            ReportKind::WerDump => wer_pid(file_name).is_some(),
        }
    }

    fn format(self) -> CrashFormat {
        match self {
            ReportKind::MacReport => CrashFormat::Ips,
            ReportKind::DesktopDump | ReportKind::RhinoFolderDump | ReportKind::WerDump => CrashFormat::Minidump,
        }
    }

    fn read_facts(self, path: &Path) -> Option<CrashFacts> {
        match self {
            ReportKind::MacReport => ips::parse(&read_prefix(path, IPS_READ_LIMIT)?).ok(),
            ReportKind::DesktopDump | ReportKind::RhinoFolderDump | ReportKind::WerDump => minidump::parse(&read_prefix(path, DUMP_READ_LIMIT)?).ok(),
        }
    }
}

fn report_in(dir: &Path, kind: ReportKind, pid: Pid, since: UnixMillis) -> Option<CrashReport> {
    let mut candidates: Vec<(UnixMillis, PathBuf)> = fs::read_dir(dir).ok()?.flatten().filter_map(|entry| candidate(&entry, kind, since)).collect();
    candidates.sort();
    candidates.into_iter().find_map(|(_, path)| attributed(path, kind, pid, since))
}

fn candidate(entry: &DirEntry, kind: ReportKind, since: UnixMillis) -> Option<(UnixMillis, PathBuf)> {
    if !kind.matches(entry.file_name().to_str()?) {
        return None;
    }
    // DirEntry metadata does not follow links, so only regular files are ever opened (never a FIFO or a link elsewhere).
    let metadata = entry.metadata().ok()?;
    let modified = UnixMillis::from_system_time(metadata.modified().ok()?);
    (metadata.is_file() && modified >= since).then(|| (modified, entry.path()))
}

fn attributed(path: PathBuf, kind: ReportKind, pid: Pid, since: UnixMillis) -> Option<CrashReport> {
    let facts = kind.read_facts(&path)?;
    let report_pid = facts.pid.or_else(|| wer_pid(path.file_name()?.to_str()?))?;
    // A minidump stamps whole seconds, so a dump from the second that holds `since` still counts.
    let second_of_since = UnixMillis::from_raw(since.raw().div_euclid(1_000).saturating_mul(1_000));
    let captured_in_time = facts.captured_at.is_none_or(|captured_at| captured_at >= second_of_since);
    (report_pid == pid && captured_in_time).then(|| CrashReport { path, format: kind.format(), pid, captured_at: facts.captured_at })
}

fn read_prefix(path: &Path, limit: u64) -> Option<Vec<u8>> {
    let mut bytes = Vec::new();
    File::open(path).ok()?.take(limit).read_to_end(&mut bytes).ok()?;
    Some(bytes)
}

fn subdirectories(dir: &Path) -> Vec<PathBuf> {
    let Ok(entries) = fs::read_dir(dir) else {
        return Vec::new();
    };
    entries.flatten().filter(|entry| entry.file_type().is_ok_and(|kind| kind.is_dir())).map(|entry| entry.path()).collect()
}

fn wer_pid(file_name: &str) -> Option<Pid> {
    let digits = strip_ignore_case(file_name, "Rhino.exe.", ".dmp")?;
    if digits.is_empty() || !digits.bytes().all(|byte| byte.is_ascii_digit()) {
        return None;
    }
    Pid::new(digits.parse().ok()?).ok()
}

fn strip_ignore_case<'a>(text: &'a str, prefix: &str, suffix: &str) -> Option<&'a str> {
    let end = text.len().checked_sub(suffix.len())?;
    let starts = text.get(..prefix.len())?.eq_ignore_ascii_case(prefix);
    let ends = text.get(end..)?.eq_ignore_ascii_case(suffix);
    let middle = text.get(prefix.len()..end)?;
    (starts && ends).then_some(middle)
}
