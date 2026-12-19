#![allow(unsafe_code, reason = "libproc, sysctl and signal calls have no safe wrapper in the allowed dependencies")]

#[path = "bundle.ai.rs"]
mod bundle;

use std::collections::BTreeSet;
use std::ffi::{OsStr, c_int, c_uint, c_void};
use std::hash::{BuildHasher as _, RandomState};
use std::os::unix::ffi::OsStrExt as _;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitStatus, Output, Stdio};
use std::ptr;
use std::sync::OnceLock;
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, TryRecvError};
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use std::{fmt, io};

use rustix::io::Errno;
use rustix::process::{Signal, geteuid, kill_process};

pub(super) use super::unix::watch_shutdown_signals;
use super::{KnownDirs, LaunchSpec, ProcessLookup, StopRequest, TargetSource};
use crate::cancel::{CancelToken, deadline_after};
use crate::domain::errors::{LaunchError, PlatformError};
use crate::domain::facts::{HostLog, PortState, ProcessStatus, WindowState};
use crate::domain::ids::{Listener, Pid, ProcessIdentity, ProcessStart};
use crate::domain::paths::AUTOSTART_PORT_ENV;
use crate::domain::text::{DETAIL_CHARS, excerpt};
pub(super) use bundle::installs;

const NONCE_ENV: &str = "RHINO_MCP_LAUNCH_NONCE";
const OPEN: &str = "/usr/bin/open";
const OPEN_WAIT: Duration = Duration::from_secs(10);
const OPEN_POLL: Duration = Duration::from_millis(20);
const ROOT_WAIT: Duration = Duration::from_secs(2);
const ROOT_POLL: Duration = Duration::from_millis(20);
const ROOT_GRACE: Duration = Duration::from_secs(5);
// Process start times are wall-clock, so a backward clock step mid-launch must not hide the Rhino; the window only has to skip long-running processes.
const CLOCK_SLACK: Duration = Duration::from_secs(600);
const MAX_ANCESTRY: usize = 64;
const MONITOR_EXECUTABLE: &[u8] = b"RhinoMonitor";
const MONITOR_PARENT_FLAG: &[u8] = b"-ppid";

const CTL_KERN: c_int = 1;
const KERN_ARGMAX: c_int = 8;
const KERN_PROC: c_int = 14;
const KERN_PROC_ALL: c_int = 0;
const KERN_PROC_PID: c_int = 1;
const KERN_PROCARGS2: c_int = 49;
const ENOMEM: i32 = 12;
const PATH_BUFFER: usize = 4096;

const KINFO_SIZE: usize = 648;
const KINFO_START_SECONDS: usize = 0;
const KINFO_START_MICROS: usize = 8;
const KINFO_PID: usize = 40;
const KINFO_EUID: usize = 420;
const KINFO_PPID: usize = 560;

const PROC_PIDLISTFDS: c_int = 1;
const PROC_PIDFDSOCKETINFO: c_int = 3;
const PROX_FDTYPE_SOCKET: u32 = 2;
const FD_SLACK: usize = 32;
const FDINFO_SIZE: usize = 8;
const FDINFO_FD: usize = 0;
const FDINFO_TYPE: usize = 4;
const SOCKET_INFO_SIZE: usize = 792;
const SOCKET_KIND: usize = 256;
const SOCKET_LOCAL_PORT: usize = 268;
const SOCKET_TCP_STATE: usize = 344;
const SOCKINFO_TCP: i32 = 2;
const TSI_S_LISTEN: i32 = 1;
const EBADF: i32 = 9;

#[derive(Clone, Copy)]
#[repr(C, align(8))]
struct KinfoProc([u8; KINFO_SIZE]);

#[derive(Clone, Copy)]
#[repr(C, align(4))]
struct FdInfo([u8; FDINFO_SIZE]);

#[repr(C, align(8))]
struct SocketInfo([u8; SOCKET_INFO_SIZE]);

unsafe extern "C" {
    fn sysctl(name: *mut c_int, name_len: c_uint, old: *mut c_void, old_len: *mut usize, new: *mut c_void, new_len: usize) -> c_int;
    fn proc_pidpath(pid: c_int, buffer: *mut c_void, buffer_size: u32) -> c_int;
    fn proc_pidinfo(pid: c_int, flavor: c_int, arg: u64, buffer: *mut c_void, buffer_size: c_int) -> c_int;
    fn proc_pidfdinfo(pid: c_int, fd: c_int, flavor: c_int, buffer: *mut c_void, buffer_size: c_int) -> c_int;
}

#[derive(Clone, Copy, Debug)]
struct ProcessRow {
    pid: Pid,
    parent: Option<Pid>,
    euid: u32,
    start: ProcessStart,
}

impl ProcessRow {
    fn parse(record: &KinfoProc) -> Option<ProcessRow> {
        let bytes = &record.0;
        let seconds = u64::try_from(i64::from_ne_bytes(field(bytes, KINFO_START_SECONDS)?)).ok()?;
        let micros = u64::try_from(i32::from_ne_bytes(field(bytes, KINFO_START_MICROS)?)).ok()?;
        let start = ProcessStart::from_raw(seconds.checked_mul(1_000_000)?.checked_add(micros)?);
        let pid = Pid::from_i64(i64::from(i32::from_ne_bytes(field(bytes, KINFO_PID)?))).ok()?;
        let parent = Pid::from_i64(i64::from(i32::from_ne_bytes(field(bytes, KINFO_PPID)?))).ok();
        let euid = u32::from_ne_bytes(field(bytes, KINFO_EUID)?);
        Some(ProcessRow { pid, parent, euid, start })
    }

    fn identity(&self) -> ProcessIdentity {
        ProcessIdentity { pid: self.pid, start: self.start }
    }

    fn started_since(&self, earliest: ProcessStart) -> bool {
        self.start.raw() >= earliest.raw()
    }
}

fn field<const N: usize>(bytes: &[u8], offset: usize) -> Option<[u8; N]> {
    bytes.get(offset..)?.first_chunk::<N>().copied()
}

fn raw_pid(pid: Pid) -> io::Result<c_int> {
    c_int::try_from(pid.get()).map_err(io::Error::other)
}

fn process_row(pid: Pid) -> io::Result<Option<ProcessRow>> {
    let Ok(raw) = raw_pid(pid) else {
        return Ok(None);
    };
    let mut name = [CTL_KERN, KERN_PROC, KERN_PROC_PID, raw];
    let mut record = KinfoProc([0; KINFO_SIZE]);
    let mut size = KINFO_SIZE;
    // SAFETY: name holds four MIB entries, record is a writable KINFO_SIZE byte buffer and size says so.
    let result = unsafe { sysctl(name.as_mut_ptr(), 4, (&raw mut record).cast(), &raw mut size, ptr::null_mut(), 0) };
    if result != 0 {
        return Err(io::Error::last_os_error());
    }
    if size == 0 {
        return Ok(None);
    }
    match ProcessRow::parse(&record) {
        Some(row) if size == KINFO_SIZE && row.pid == pid => Ok(Some(row)),
        _ => Err(io::Error::new(io::ErrorKind::InvalidData, format!("unexpected process record for pid {pid}"))),
    }
}

pub(super) fn lookup(pid: Pid) -> ProcessLookup {
    match process_row(pid) {
        Ok(Some(row)) => ProcessLookup::Found(row.start),
        Ok(None) => ProcessLookup::Missing,
        Err(error) if error.kind() == io::ErrorKind::PermissionDenied => ProcessLookup::Unreadable,
        Err(error) => ProcessLookup::Failed(error),
    }
}

pub(super) fn listener_state(listener: Listener) -> Option<PortState> {
    let pid = raw_pid(listener.pid).ok()?;
    let size = c_int::try_from(SOCKET_INFO_SIZE).ok()?;
    let mut info = SocketInfo([0; SOCKET_INFO_SIZE]);
    for fd in open_sockets(pid)? {
        // SAFETY: info is a writable, 8-aligned buffer of size bytes, the size of struct socket_fdinfo, and the kernel writes at most size bytes.
        let written = unsafe { proc_pidfdinfo(pid, fd, PROC_PIDFDSOCKETINFO, (&raw mut info).cast(), size) };
        if written == size {
            if listening_port(&info) == Some(listener.port.get()) {
                return Some(PortState::Listening);
            }
        } else if written != 0 || io::Error::last_os_error().raw_os_error() != Some(EBADF) {
            return None;
        }
    }
    Some(PortState::Refused)
}

fn open_sockets(pid: c_int) -> Option<Vec<c_int>> {
    // SAFETY: a null buffer of size zero only asks how many bytes the descriptor list needs.
    let needed = unsafe { proc_pidinfo(pid, PROC_PIDLISTFDS, 0, ptr::null_mut(), 0) };
    let count = usize::try_from(needed).ok().filter(|needed| *needed > 0)? / FDINFO_SIZE + FD_SLACK;
    let mut records = vec![FdInfo([0; FDINFO_SIZE]); count];
    let capacity = c_int::try_from(count.checked_mul(FDINFO_SIZE)?).ok()?;
    // SAFETY: records is a writable buffer of capacity bytes of 4-aligned proc_fdinfo records, and the kernel writes at most capacity bytes.
    let written = unsafe { proc_pidinfo(pid, PROC_PIDLISTFDS, 0, records.as_mut_ptr().cast(), capacity) };
    if written <= 0 || written >= capacity {
        return None;
    }
    records.truncate(usize::try_from(written).ok()? / FDINFO_SIZE);
    Some(
        records
            .iter()
            .filter_map(|record| {
                let fd = i32::from_ne_bytes(field(&record.0, FDINFO_FD)?);
                (u32::from_ne_bytes(field(&record.0, FDINFO_TYPE)?) == PROX_FDTYPE_SOCKET).then_some(fd)
            })
            .collect(),
    )
}

fn listening_port(info: &SocketInfo) -> Option<u16> {
    let bytes = &info.0;
    let tcp = i32::from_ne_bytes(field(bytes, SOCKET_KIND)?) == SOCKINFO_TCP;
    let listening = i32::from_ne_bytes(field(bytes, SOCKET_TCP_STATE)?) == TSI_S_LISTEN;
    let port = u16::try_from(i32::from_ne_bytes(field(bytes, SOCKET_LOCAL_PORT)?)).ok()?;
    (tcp && listening).then(|| u16::from_be(port))
}

fn process_table() -> io::Result<Vec<ProcessRow>> {
    let mut name = [CTL_KERN, KERN_PROC, KERN_PROC_ALL];
    for _ in 0..4 {
        let mut size = 0;
        // SAFETY: name holds three MIB entries; a null old pointer only asks for the size, written to size.
        let result = unsafe { sysctl(name.as_mut_ptr(), 3, ptr::null_mut(), &raw mut size, ptr::null_mut(), 0) };
        if result != 0 {
            return Err(io::Error::last_os_error());
        }
        let mut records = vec![KinfoProc([0; KINFO_SIZE]); size / KINFO_SIZE + 64];
        let mut size = records.len().saturating_mul(KINFO_SIZE);
        // SAFETY: records is a writable buffer of exactly size bytes, and the kernel writes at most size bytes.
        let result = unsafe { sysctl(name.as_mut_ptr(), 3, records.as_mut_ptr().cast(), &raw mut size, ptr::null_mut(), 0) };
        if result == 0 {
            records.truncate(size / KINFO_SIZE);
            return Ok(records.iter().filter_map(ProcessRow::parse).collect());
        }
        let error = io::Error::last_os_error();
        if error.raw_os_error() != Some(ENOMEM) {
            return Err(error);
        }
    }
    Err(io::Error::other("the process table kept outgrowing its buffer"))
}

fn executable(pid: Pid) -> Option<PathBuf> {
    let raw = raw_pid(pid).ok()?;
    let mut buffer = [0_u8; PATH_BUFFER];
    let capacity = u32::try_from(buffer.len()).ok()?;
    // SAFETY: buffer is writable for capacity bytes and proc_pidpath writes at most that many.
    let length = unsafe { proc_pidpath(raw, buffer.as_mut_ptr().cast(), capacity) };
    let length = usize::try_from(length).ok().filter(|length| *length > 0)?;
    Some(PathBuf::from(OsStr::from_bytes(buffer.get(..length)?)))
}

struct ArgsBuffer(Vec<u8>);

impl fmt::Debug for ArgsBuffer {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "ArgsBuffer({} bytes)", self.0.len())
    }
}

impl ArgsBuffer {
    fn new() -> io::Result<ArgsBuffer> {
        let mut name = [CTL_KERN, KERN_ARGMAX];
        let mut max: c_int = 0;
        let mut size = size_of::<c_int>();
        // SAFETY: max is a writable c_int and size holds its size.
        let result = unsafe { sysctl(name.as_mut_ptr(), 2, (&raw mut max).cast(), &raw mut size, ptr::null_mut(), 0) };
        if result != 0 {
            return Err(io::Error::last_os_error());
        }
        Ok(ArgsBuffer(vec![0; usize::try_from(max).map_err(io::Error::other)?]))
    }

    fn read(&mut self, pid: Pid) -> Option<ProcArgs<'_>> {
        let mut name = [CTL_KERN, KERN_PROCARGS2, raw_pid(pid).ok()?];
        let mut size = self.0.len();
        // SAFETY: the buffer is writable for size bytes and the kernel writes at most size bytes.
        let result = unsafe { sysctl(name.as_mut_ptr(), 3, self.0.as_mut_ptr().cast(), &raw mut size, ptr::null_mut(), 0) };
        if result != 0 {
            return None;
        }
        ProcArgs::parse(self.0.get(..size)?)
    }
}

struct ProcArgs<'a> {
    executable: &'a [u8],
    args: Vec<&'a [u8]>,
    env: Vec<&'a [u8]>,
}

impl<'a> ProcArgs<'a> {
    fn parse(data: &'a [u8]) -> Option<ProcArgs<'a>> {
        let (argc, rest) = data.split_first_chunk::<4>()?;
        let argc = usize::try_from(i32::from_ne_bytes(*argc)).ok()?;
        let mut strings = rest.split(|byte| *byte == 0);
        let executable = strings.next()?;
        let mut strings = strings.skip_while(|string| string.is_empty());
        let args = strings.by_ref().take(argc).collect();
        let env = strings.take_while(|string| !string.is_empty()).collect();
        Some(ProcArgs { executable, args, env })
    }

    fn carries(&self, marker: &[u8]) -> bool {
        self.env.contains(&marker)
    }

    fn is_monitor_of(&self, rhino: Pid) -> bool {
        let rhino = rhino.to_string();
        let named = Path::new(OsStr::from_bytes(self.executable)).file_name().is_some_and(|name| name.as_bytes() == MONITOR_EXECUTABLE);
        named && self.args.windows(2).any(|pair| matches!(pair, [flag, value] if *flag == MONITOR_PARENT_FLAG && *value == rhino.as_bytes()))
    }
}

fn kill_verified(identity: ProcessIdentity) -> io::Result<()> {
    match process_row(identity.pid)? {
        Some(row) if row.start == identity.start => {}
        _ => return Ok(()),
    }
    let pid = rustix::process::Pid::from_raw(raw_pid(identity.pid)?).ok_or_else(|| io::Error::other("pid 0 cannot be signalled"))?;
    match kill_process(pid, Signal::KILL) {
        Ok(()) | Err(Errno::SRCH) => Ok(()),
        Err(error) => Err(error.into()),
    }
}

fn unix_micros(time: SystemTime) -> ProcessStart {
    let micros = time.duration_since(UNIX_EPOCH).map_or(0, |since| u64::try_from(since.as_micros()).unwrap_or(u64::MAX));
    ProcessStart::from_raw(micros)
}

fn nonce() -> String {
    let high = RandomState::new().hash_one((std::process::id(), SystemTime::now()));
    let low = RandomState::new().hash_one(high);
    format!("{high:016x}{low:016x}")
}

#[derive(Debug)]
enum OpenState {
    Running(Receiver<io::Result<Output>>),
    Finished(Instant),
}

#[derive(Debug)]
pub(super) struct Launched {
    marker: Vec<u8>,
    earliest: ProcessStart,
    open: OpenState,
    root: OnceLock<ProcessIdentity>,
    args: Option<ArgsBuffer>,
}

pub(super) fn launch(spec: &LaunchSpec<'_>, cancel: &CancelToken) -> Result<Launched, LaunchError> {
    let target = spec.target;
    if !target.path.exists() {
        return Err(LaunchError::NotFound { path: target.path.clone() });
    }
    if target.source == TargetSource::Installed
        && let Some(pid) = running_instance(&target.path)
    {
        return Err(LaunchError::AlreadyRunning { pid: Some(pid) });
    }
    let nonce = nonce();
    let earliest = unix_micros(SystemTime::now().checked_sub(CLOCK_SLACK).unwrap_or(UNIX_EPOCH));
    let mut command = Command::new(OPEN);
    if target.source == TargetSource::Override {
        command.arg("-n");
    }
    command.arg("-a").arg(&target.path).args(["--args", "-nosplash", "-runscript=_MCPSpawn"]);
    command.env(AUTOSTART_PORT_ENV, spec.port.to_string()).env(NONCE_ENV, &nonce);
    command.stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::piped());
    let child = command.spawn().map_err(|error| LaunchError::Os { detail: format!("could not run {OPEN}: {error}") })?;
    let (sender, receiver) = mpsc::channel();
    thread::Builder::new()
        .name("open".to_owned())
        .spawn(move || sender.send(child.wait_with_output()))
        .map_err(|error| LaunchError::Os { detail: format!("could not wait for {OPEN}: {error}") })?;
    let open = wait_for_open(receiver, cancel)?;
    let marker = format!("{NONCE_ENV}={nonce}").into_bytes();
    let launched = Launched { marker, earliest, open, root: OnceLock::new(), args: None };
    // open can exit before LaunchServices spawns the app; finding it here keeps an early kill_tree from missing it.
    if matches!(launched.open, OpenState::Finished(_)) {
        let deadline = deadline_after(ROOT_WAIT);
        while launched.root().is_none() && Instant::now() < deadline {
            if cancel.sleep(ROOT_POLL).is_err() {
                break;
            }
        }
    }
    Ok(launched)
}

// A cancelled wait still hands back the launch, so the caller can kill whatever open goes on to start.
fn wait_for_open(receiver: Receiver<io::Result<Output>>, cancel: &CancelToken) -> Result<OpenState, LaunchError> {
    let deadline = deadline_after(OPEN_WAIT);
    loop {
        match receiver.recv_timeout(OPEN_POLL.min(deadline.saturating_duration_since(Instant::now()))) {
            Ok(Ok(output)) if output.status.success() => return Ok(OpenState::Finished(Instant::now())),
            Ok(Ok(output)) => return Err(LaunchError::Os { detail: open_failure(output.status, &output.stderr) }),
            Ok(Err(error)) => return Err(LaunchError::Os { detail: format!("waiting for {OPEN} failed: {error}") }),
            Err(RecvTimeoutError::Timeout) if Instant::now() < deadline && !cancel.is_cancelled() => {}
            Err(RecvTimeoutError::Timeout) => return Ok(OpenState::Running(receiver)),
            Err(RecvTimeoutError::Disconnected) => return Err(LaunchError::Os { detail: format!("lost track of {OPEN}") }),
        }
    }
}

fn open_failure(status: ExitStatus, stderr: &[u8]) -> String {
    let stderr = String::from_utf8_lossy(stderr);
    format!("{OPEN} {status}: {}", excerpt(stderr.trim(), DETAIL_CHARS))
}

fn running_instance(bundle: &Path) -> Option<Pid> {
    let plist = bundle::info_plist(bundle);
    let identifier = plist.as_deref().and_then(|plist| bundle::plist_string(plist, bundle::IDENTIFIER_KEY));
    let executable_name = plist.as_deref().and_then(|plist| bundle::plist_string(plist, bundle::EXECUTABLE_KEY));
    let me = geteuid().as_raw();
    let table = process_table().ok()?;
    table.iter().filter(|row| row.euid == me).find_map(|row| {
        let path = executable(row.pid)?;
        let app = bundle::enclosing_app(&path)?;
        let same_bundle = app == bundle
            || (identifier.is_some()
                && path.file_name().and_then(OsStr::to_str) == executable_name
                && bundle::info_plist(app).as_deref().and_then(|plist| bundle::plist_string(plist, bundle::IDENTIFIER_KEY)) == identifier);
        same_bundle.then_some(row.pid)
    })
}

impl Launched {
    pub(super) fn pid(&self) -> Option<Pid> {
        self.root().map(|root| root.pid)
    }

    pub(super) fn owns(&mut self, pid: Pid) -> bool {
        let root = self.root();
        if root.is_some_and(|root| (root.pid == pid && is_current(root)) || descends_from(pid, root)) {
            return true;
        }
        if self.args.is_none() {
            self.args = ArgsBuffer::new().ok();
        }
        self.args.as_mut().is_some_and(|buffer| buffer.read(pid).is_some_and(|args| args.carries(&self.marker)))
    }

    pub(super) fn status(&mut self) -> ProcessStatus {
        self.poll_open();
        match (self.root(), &self.open) {
            (Some(root), _) => match lookup(root.pid) {
                ProcessLookup::Found(start) if start == root.start => ProcessStatus::Running,
                ProcessLookup::Found(_) | ProcessLookup::Missing => ProcessStatus::Exited { code: None },
                ProcessLookup::Unreadable | ProcessLookup::Failed(_) => ProcessStatus::Unknown,
            },
            (None, OpenState::Finished(at)) if at.elapsed() >= ROOT_GRACE => ProcessStatus::Exited { code: None },
            (None, _) => ProcessStatus::Unknown,
        }
    }

    pub(super) fn window(&self) -> WindowState {
        WindowState::Unknown
    }

    pub(super) fn host_log(&self) -> Option<HostLog> {
        None
    }

    pub(super) fn request_stop(&mut self) -> Result<StopRequest, PlatformError> {
        Ok(StopRequest::NeedsQuitApp)
    }

    pub(super) fn kill_tree(&mut self) -> Result<(), PlatformError> {
        let failure = |detail: String| PlatformError { op: "kill the launched Rhino", detail };
        let table = process_table().map_err(|error| failure(error.to_string()))?;
        let root = self.root_from(&table);
        let failures: Vec<String> = self
            .tree(&table, root)
            .into_iter()
            .filter_map(|identity| kill_verified(identity).err().map(|error| format!("pid {}: {error}", identity.pid)))
            .collect();
        if failures.is_empty() { Ok(()) } else { Err(failure(failures.join("; "))) }
    }

    fn poll_open(&mut self) {
        if let OpenState::Running(receiver) = &self.open
            && !matches!(receiver.try_recv(), Err(TryRecvError::Empty))
        {
            self.open = OpenState::Finished(Instant::now());
        }
    }

    fn root(&self) -> Option<ProcessIdentity> {
        match self.root.get() {
            Some(root) => Some(*root),
            None => self.root_from(&process_table().ok()?),
        }
    }

    fn root_from(&self, table: &[ProcessRow]) -> Option<ProcessIdentity> {
        if let Some(root) = self.root.get() {
            return Some(*root);
        }
        let found = self.find_root(table)?;
        Some(*self.root.get_or_init(|| found))
    }

    fn find_root(&self, table: &[ProcessRow]) -> Option<ProcessIdentity> {
        let mut buffer = ArgsBuffer::new().ok()?;
        let me = geteuid().as_raw();
        let own_pid = Pid::new(std::process::id()).ok();
        table
            .iter()
            .filter(|row| row.euid == me && row.started_since(self.earliest) && Some(row.pid) != own_pid)
            .filter(|row| {
                buffer.read(row.pid).is_some_and(|args| {
                    let monitor = Path::new(OsStr::from_bytes(args.executable)).file_name().is_some_and(|name| name.as_bytes() == MONITOR_EXECUTABLE);
                    args.carries(&self.marker) && !monitor && !is_open(args.executable)
                })
            })
            .min_by_key(|row| (row.start.raw(), row.pid))
            .map(ProcessRow::identity)
    }

    fn tree(&self, table: &[ProcessRow], root: Option<ProcessIdentity>) -> Vec<ProcessIdentity> {
        let me = geteuid().as_raw();
        let holder_start = root.and_then(|root| table.iter().find(|row| row.pid == root.pid)).map(|row| row.start);
        let current = root.is_some_and(|root| holder_start == Some(root.start));
        let recycled = root.is_some_and(|root| holder_start.is_some_and(|start| start != root.start));
        let mut members = BTreeSet::new();
        if let Ok(mut buffer) = ArgsBuffer::new() {
            for row in table.iter().filter(|row| row.euid == me && row.started_since(self.earliest)) {
                let Some(args) = buffer.read(row.pid) else {
                    continue;
                };
                let monitor = !recycled && root.is_some_and(|root| row.started_since(root.start) && args.is_monitor_of(root.pid));
                if monitor || (args.carries(&self.marker) && !is_open(args.executable)) {
                    members.insert((row.pid, row.start.raw()));
                }
            }
        }
        if let Some(root) = root.filter(|_| current) {
            let mut frontier = vec![root.pid];
            while let Some(parent) = frontier.pop() {
                for child in table.iter().filter(|row| row.parent == Some(parent) && row.started_since(root.start)) {
                    if members.insert((child.pid, child.start.raw())) {
                        frontier.push(child.pid);
                    }
                }
            }
        }
        if let Some(root) = root {
            members.remove(&(root.pid, root.start.raw()));
        }
        let mut tree: Vec<ProcessIdentity> = members.into_iter().map(|(pid, start)| ProcessIdentity { pid, start: ProcessStart::from_raw(start) }).collect();
        tree.extend(root);
        tree
    }
}

fn is_open(executable: &[u8]) -> bool {
    executable == OPEN.as_bytes()
}

fn is_current(identity: ProcessIdentity) -> bool {
    matches!(lookup(identity.pid), ProcessLookup::Found(start) if start == identity.start)
}

fn descends_from(pid: Pid, root: ProcessIdentity) -> bool {
    let mut current = pid;
    for _ in 0..MAX_ANCESTRY {
        let Ok(Some(row)) = process_row(current) else {
            return false;
        };
        if !row.started_since(root.start) {
            return false;
        }
        match row.parent {
            Some(parent) if parent == root.pid => return is_current(root),
            Some(parent) => current = parent,
            None => return false,
        }
    }
    false
}

pub(super) fn launchable(path: &Path) -> Option<PathBuf> {
    path.exists().then(|| path.to_path_buf())
}

pub(super) fn app_data_dir() -> Option<PathBuf> {
    Some(std::env::home_dir()?.join("Library").join("Application Support"))
}

pub(super) fn known_dirs() -> KnownDirs {
    KnownDirs { home: std::env::home_dir(), desktop: None, local_app_data: None }
}
