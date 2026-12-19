#[cfg(not(any(target_os = "macos", target_os = "linux", windows)))]
compile_error!("rhino-mcp-router supports Windows, macOS and Linux only");

#[cfg(target_os = "macos")]
#[path = "macos.ai.rs"]
mod os;

#[cfg(target_os = "linux")]
#[path = "linux.ai.rs"]
mod os;

#[cfg(windows)]
#[path = "windows.ai.rs"]
mod os;

#[cfg(unix)]
#[path = "unix.ai.rs"]
mod unix;

#[path = "locator.ai.rs"]
mod locator;

use std::io;
use std::net::{Ipv4Addr, Ipv6Addr, SocketAddr, TcpStream};
use std::path::{Path, PathBuf};
use std::time::Duration;

use crate::cancel::{CancelToken, Shutdown};
use crate::domain::errors::{LaunchError, PlatformError};
use crate::domain::facts::{HostLog, Liveness, PortState, ProcessStatus, WindowState};
use crate::domain::ids::{Listener, Pid, Port, ProcessIdentity, ProcessStart, SlotId};

pub use locator::{LaunchTarget, Locator, TargetSource};

#[derive(Clone, PartialEq, Eq, Debug, Default)]
pub struct KnownDirs {
    pub home: Option<PathBuf>,
    pub desktop: Option<PathBuf>,
    pub local_app_data: Option<PathBuf>,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub struct LaunchSpec<'a> {
    pub target: &'a LaunchTarget,
    pub port: Port,
    pub slot: &'a SlotId,
    pub logs_dir: &'a Path,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum StopRequest {
    Signalled,
    NeedsQuitApp,
}

#[derive(Debug)]
pub struct LaunchedProcess {
    inner: os::Launched,
}

impl LaunchedProcess {
    pub fn pid(&self) -> Option<Pid> {
        self.inner.pid()
    }

    pub fn owns(&mut self, pid: Pid) -> bool {
        self.inner.owns(pid)
    }

    pub fn status(&mut self) -> ProcessStatus {
        self.inner.status()
    }

    pub fn has_exited(&mut self) -> bool {
        matches!(self.status(), ProcessStatus::Exited { .. })
    }

    pub fn window(&self) -> WindowState {
        self.inner.window()
    }

    pub fn host_log(&self) -> Option<HostLog> {
        self.inner.host_log()
    }

    pub fn request_stop(&mut self) -> Result<StopRequest, PlatformError> {
        self.inner.request_stop()
    }

    pub fn kill_tree(&mut self) -> Result<(), PlatformError> {
        self.inner.kill_tree()
    }
}

#[derive(Debug)]
enum ProcessLookup {
    Found(ProcessStart),
    Unreadable,
    Missing,
    Failed(io::Error),
}

pub fn current_process() -> Result<ProcessIdentity, PlatformError> {
    let failure = |detail: String| PlatformError { op: "read this process's identity", detail };
    let pid = Pid::new(std::process::id()).map_err(|error| failure(error.to_string()))?;
    match os::lookup(pid) {
        ProcessLookup::Found(start) => Ok(ProcessIdentity { pid, start }),
        ProcessLookup::Failed(error) => Err(failure(error.to_string())),
        ProcessLookup::Unreadable | ProcessLookup::Missing => Err(failure(format!("the process table has no readable entry for pid {pid}"))),
    }
}

pub fn liveness(pid: Pid) -> Liveness {
    match os::lookup(pid) {
        ProcessLookup::Found(_) | ProcessLookup::Unreadable => Liveness::Alive,
        ProcessLookup::Missing => Liveness::Gone,
        ProcessLookup::Failed(_) => Liveness::Unknown,
    }
}

pub fn identity_liveness(identity: &ProcessIdentity) -> Liveness {
    match os::lookup(identity.pid) {
        ProcessLookup::Found(start) if start == identity.start => Liveness::Alive,
        ProcessLookup::Found(_) | ProcessLookup::Missing => Liveness::Gone,
        ProcessLookup::Unreadable | ProcessLookup::Failed(_) => Liveness::Unknown,
    }
}

pub fn listener_state(listener: Listener) -> Option<PortState> {
    os::listener_state(listener)
}

// A connect cannot tell a listener from a newcomer on its port, but the process's own sockets can (Windows HttpListener sockets belong to http.sys).
pub fn probe_listener(listener: Listener, timeout: Duration) -> PortState {
    os::listener_state(listener).unwrap_or_else(|| probe_port(listener.port, timeout))
}

pub fn probe_port(port: Port, timeout: Duration) -> PortState {
    #[cfg(windows)]
    if let Some(state) = os::listener_table_state(port) {
        return state;
    }
    match connect(SocketAddr::from((Ipv4Addr::LOCALHOST, port.get())), timeout) {
        Ok(()) => PortState::Listening,
        Err(error) if error.kind() == io::ErrorKind::ConnectionRefused => probe_ipv6(port, timeout),
        Err(_) => PortState::Inconclusive,
    }
}

fn probe_ipv6(port: Port, timeout: Duration) -> PortState {
    match connect(SocketAddr::from((Ipv6Addr::LOCALHOST, port.get())), timeout) {
        Ok(()) => PortState::Listening,
        Err(error) if error.kind() == io::ErrorKind::TimedOut => PortState::Inconclusive,
        Err(_) => PortState::Refused,
    }
}

fn connect(address: SocketAddr, timeout: Duration) -> io::Result<()> {
    TcpStream::connect_timeout(&address, timeout).map(drop)
}

pub fn app_data_dir() -> Option<PathBuf> {
    os::app_data_dir()
}

pub fn known_dirs() -> KnownDirs {
    os::known_dirs()
}

pub fn watch_shutdown_signals(shutdown: &Shutdown) -> Result<(), PlatformError> {
    os::watch_shutdown_signals(shutdown)
}

pub fn launch(spec: &LaunchSpec<'_>, cancel: &CancelToken) -> Result<LaunchedProcess, LaunchError> {
    os::launch(spec, cancel).map(|inner| LaunchedProcess { inner })
}
