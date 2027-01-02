#![allow(unsafe_code, reason = "localtime_r has no safe wrapper in the allowed dependencies")]

#[path = "host_log.ai.rs"]
mod host_log;

use std::fs;
use std::io::{self, ErrorKind};
use std::os::unix::process::CommandExt as _;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use rustix::io::Errno;
use rustix::process::{Signal, WaitId, WaitIdOptions, kill_process, kill_process_group, waitid};

use super::locator::{Channel, Install};
pub(super) use super::unix::watch_shutdown_signals;
use super::{KnownDirs, LaunchSpec, ProcessLookup, StopRequest};
use crate::cancel::CancelToken;
use crate::domain::errors::{LaunchError, PlatformError};
use crate::domain::facts::{HostLog, PortState, ProcessStatus, WindowState};
use crate::domain::ids::{Listener, Pid, ProcessIdentity, ProcessStart};
use crate::domain::paths::AUTOSTART_PORT_ENV;

const HOST_EXECUTABLE: &str = "rhino-mcp-host";
const INSTALLED_HOST: &str = "/usr/lib/rhino3d/rhino-mcp-host";
const INSTALLED_MAJOR: u32 = 9;
const ESRCH: i32 = 3;
const ZOMBIE: u8 = b'Z';
const DRAIN_WAIT: Duration = Duration::from_millis(500);
const TM_SECOND: usize = 0;
const TM_MINUTE: usize = 4;
const TM_HOUR: usize = 8;

struct Stat {
    state: u8,
    parent: Option<Pid>,
    group: Option<Pid>,
    start: ProcessStart,
}

fn parse_stat(stat: &[u8]) -> Option<Stat> {
    let command_end = stat.iter().rposition(|byte| *byte == b')')?;
    let mut fields = std::str::from_utf8(stat.get(command_end + 1..)?).ok()?.split_ascii_whitespace();
    let state = *fields.next()?.as_bytes().first()?;
    let parent = fields.next()?.parse().ok()?;
    let group = fields.next()?.parse().ok()?;
    let start = fields.nth(16)?.parse().ok()?;
    Some(Stat { state, parent: Pid::from_i64(parent).ok(), group: Pid::from_i64(group).ok(), start: ProcessStart::from_raw(start) })
}

fn read_stat(pid: Pid) -> io::Result<Option<Stat>> {
    match fs::read(format!("/proc/{pid}/stat")) {
        Ok(bytes) => parse_stat(&bytes).map(Some).ok_or_else(|| io::Error::new(ErrorKind::InvalidData, format!("/proc/{pid}/stat could not be parsed"))),
        Err(error) if error.kind() == ErrorKind::NotFound || error.raw_os_error() == Some(ESRCH) => Ok(None),
        Err(error) => Err(error),
    }
}

pub(super) fn lookup(pid: Pid) -> ProcessLookup {
    match read_stat(pid) {
        // A host this router launched stays a zombie until it is dropped (see Launched::status); it has exited, so it reads as gone.
        Ok(Some(stat)) if stat.state == ZOMBIE && stat.parent.is_some_and(|parent| parent.get() == std::process::id()) => ProcessLookup::Missing,
        Ok(Some(stat)) => ProcessLookup::Found(stat.start),
        Ok(None) => ProcessLookup::Missing,
        Err(error) if error.kind() == ErrorKind::PermissionDenied => ProcessLookup::Unreadable,
        Err(error) => ProcessLookup::Failed(error),
    }
}

pub(super) fn listener_state(_: Listener) -> Option<PortState> {
    None
}

#[derive(Debug)]
pub(super) struct Launched {
    child: Child,
    identity: ProcessIdentity,
    output: host_log::HostOutput,
}

pub(super) fn launch(spec: &LaunchSpec<'_>, _cancel: &CancelToken) -> Result<Launched, LaunchError> {
    let host = &spec.target.path;
    if !host.is_file() {
        return Err(LaunchError::NotFound { path: host.clone() });
    }
    let mut command = Command::new(host);
    if let Some(directory) = host.parent() {
        command.current_dir(directory);
    }
    command.env(AUTOSTART_PORT_ENV, spec.port.to_string()).stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::piped()).process_group(0);
    let mut child = command.spawn().map_err(|error| LaunchError::Os { detail: format!("could not start {}: {error}", host.display()) })?;
    let tracked = identify(&child).and_then(|identity| Ok((identity, host_log::capture(&mut child, spec.logs_dir, spec.slot, identity.pid)?)));
    match tracked {
        Ok((identity, output)) => Ok(Launched { child, identity, output }),
        Err(error) => {
            let _ = child.kill();
            let _ = child.wait();
            Err(LaunchError::Os { detail: format!("{} started but could not be tracked: {error}", host.display()) })
        }
    }
}

fn identify(child: &Child) -> io::Result<ProcessIdentity> {
    let pid = Pid::new(child.id()).map_err(io::Error::other)?;
    let stat = read_stat(pid)?.ok_or_else(|| io::Error::new(ErrorKind::NotFound, format!("/proc/{pid} is missing")))?;
    Ok(ProcessIdentity { pid, start: stat.start })
}

impl Launched {
    pub(super) fn pid(&self) -> Option<Pid> {
        Some(self.identity.pid)
    }

    pub(super) fn owns(&self, pid: Pid) -> bool {
        pid == self.identity.pid || matches!(read_stat(pid), Ok(Some(stat)) if stat.group == Some(self.identity.pid))
    }

    pub(super) fn status(&mut self) -> ProcessStatus {
        // NOWAIT leaves the zombie unreaped, so its pid and process group stay reserved and kill_tree can never signal a stranger.
        match waitid(WaitId::Pid(self.host()), WaitIdOptions::EXITED | WaitIdOptions::NOHANG | WaitIdOptions::NOWAIT) {
            Ok(Some(exit)) => {
                self.output.wait_drained(DRAIN_WAIT);
                ProcessStatus::Exited { code: exit.exit_status().map(i64::from) }
            }
            Ok(None) => ProcessStatus::Running,
            Err(_) => ProcessStatus::Unknown,
        }
    }

    pub(super) fn window(&self) -> WindowState {
        WindowState::Unknown
    }

    pub(super) fn host_log(&self) -> Option<HostLog> {
        self.output.host_log()
    }

    pub(super) fn request_stop(&mut self) -> Result<StopRequest, PlatformError> {
        drop(self.child.stdin.take());
        kill_process(self.host(), Signal::TERM).map_err(|error| PlatformError { op: "send SIGTERM to rhino-mcp-host", detail: error.to_string() })?;
        Ok(StopRequest::Signalled)
    }

    pub(super) fn kill_tree(&mut self) -> Result<(), PlatformError> {
        let group = match kill_process_group(self.host(), Signal::KILL) {
            Ok(()) | Err(Errno::SRCH) => Ok(()),
            Err(error) => Err(format!("process group {}: {error}", self.identity.pid)),
        };
        let host = self.child.kill().map_err(|error| format!("pid {}: {error}", self.identity.pid));
        let failures: Vec<String> = [group, host].into_iter().filter_map(Result::err).collect();
        if failures.is_empty() { Ok(()) } else { Err(PlatformError { op: "kill rhino-mcp-host and its process group", detail: failures.join("; ") }) }
    }

    fn host(&self) -> rustix::process::Pid {
        rustix::process::Pid::from_child(&self.child)
    }
}

impl Drop for Launched {
    fn drop(&mut self) {
        let _ = self.child.try_wait();
    }
}

#[repr(C, align(8))]
struct BrokenDownTime([u8; 64]);

unsafe extern "C" {
    fn localtime_r(time: *const i64, result: *mut BrokenDownTime) -> *mut BrokenDownTime;
}

fn clock() -> String {
    let now = SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default();
    let seconds = i64::try_from(now.as_secs()).unwrap_or(i64::MAX);
    let mut time = BrokenDownTime([0; 64]);
    // SAFETY: localtime_r reads one time_t and writes one struct tm, 56 bytes on 64-bit glibc and musl, into this 64-byte aligned buffer.
    unsafe { localtime_r(&raw const seconds, &raw mut time) };
    let field = |offset: usize| time.0.get(offset..).and_then(<[u8]>::first_chunk::<4>).map_or(0, |bytes| i32::from_ne_bytes(*bytes));
    format!("{:02}:{:02}:{:02}.{:03}", field(TM_HOUR), field(TM_MINUTE), field(TM_SECOND), now.subsec_millis())
}

pub(super) fn installs() -> Vec<Install> {
    let path = PathBuf::from(INSTALLED_HOST);
    match fs::metadata(&path) {
        Ok(metadata) if metadata.is_file() => vec![Install { major: INSTALLED_MAJOR, channel: Channel::Release, modified: metadata.modified().ok(), path }],
        _ => Vec::new(),
    }
}

pub(super) fn launchable(path: &Path) -> Option<PathBuf> {
    if path.is_dir() {
        let host = path.join(HOST_EXECUTABLE);
        host.is_file().then_some(host)
    } else {
        path.is_file().then(|| path.to_path_buf())
    }
}

pub(super) fn app_data_dir() -> Option<PathBuf> {
    match std::env::var_os("XDG_CONFIG_HOME").map(PathBuf::from) {
        Some(config) if config.is_absolute() => Some(config),
        _ => Some(std::env::home_dir()?.join(".config")),
    }
}

pub(super) fn known_dirs() -> KnownDirs {
    KnownDirs { home: std::env::home_dir(), desktop: None, local_app_data: None }
}
