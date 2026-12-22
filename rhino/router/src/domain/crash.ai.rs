use std::fmt;
use std::path::PathBuf;

use super::ids::{Pid, UnixMillis};

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum CrashFormat {
    Ips,
    Minidump,
}

impl fmt::Display for CrashFormat {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            CrashFormat::Ips => "macOS .ips report",
            CrashFormat::Minidump => "Windows minidump",
        })
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug, Default)]
pub struct CrashFacts {
    pub pid: Option<Pid>,
    pub captured_at: Option<UnixMillis>,
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub struct CrashReport {
    pub path: PathBuf,
    pub format: CrashFormat,
    pub pid: Pid,
    pub captured_at: Option<UnixMillis>,
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub struct CrashParseError {
    pub format: CrashFormat,
    pub detail: String,
}

impl fmt::Display for CrashParseError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "unreadable {}: {}", self.format, self.detail)
    }
}

impl std::error::Error for CrashParseError {}
