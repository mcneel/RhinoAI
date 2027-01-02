#![allow(unsafe_code, reason = "Win32 calls through windows-sys are unsafe by definition")]

use std::collections::{BTreeMap, BTreeSet};
use std::ffi::{CStr, OsStr, OsString, c_void};
use std::fs;
use std::io;
use std::mem::{offset_of, transmute};
use std::net::Ipv6Addr;
use std::os::windows::ffi::{OsStrExt as _, OsStringExt as _};
use std::os::windows::io::{AsRawHandle as _, FromRawHandle as _, HandleOrInvalid, HandleOrNull, OwnedHandle};
use std::path::{Path, PathBuf};
use std::ptr;
use std::slice;
use std::sync::OnceLock;
use std::time::Duration;

use windows_sys::Win32::Foundation::{
    ERROR_ACCESS_DENIED, ERROR_INSUFFICIENT_BUFFER, ERROR_INVALID_PARAMETER, ERROR_MORE_DATA, ERROR_SUCCESS, FALSE, FILETIME, HANDLE, HWND, LPARAM, NO_ERROR,
    TRUE, WAIT_OBJECT_0, WAIT_TIMEOUT,
};
use windows_sys::Win32::Globalization::lstrlenW;
use windows_sys::Win32::NetworkManagement::IpHelper::{
    GetExtendedTcpTable, MIB_TCP6ROW_OWNER_PID, MIB_TCP6TABLE_OWNER_PID, MIB_TCPROW_OWNER_PID, MIB_TCPTABLE_OWNER_PID, TCP_TABLE_OWNER_PID_LISTENER,
};
use windows_sys::Win32::Networking::WinSock::{AF_INET, AF_INET6};
use windows_sys::Win32::System::Console::{CTRL_BREAK_EVENT, CTRL_C_EVENT, CTRL_CLOSE_EVENT, CTRL_LOGOFF_EVENT, CTRL_SHUTDOWN_EVENT, SetConsoleCtrlHandler};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS};
use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW};
use windows_sys::Win32::System::Registry::{HKEY_CURRENT_USER, RRF_RT_REG_SZ, RegGetValueW};
use windows_sys::Win32::System::SystemInformation::GetSystemDirectoryW;
use windows_sys::Win32::System::Threading::{
    CREATE_BREAKAWAY_FROM_JOB, CREATE_UNICODE_ENVIRONMENT, CreateProcessW, GetExitCodeProcess, GetProcessTimes, OpenProcess, PROCESS_INFORMATION,
    PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE, PROCESS_TERMINATE, STARTUPINFOW, TerminateProcess, WaitForSingleObject,
};
use windows_sys::Win32::UI::Shell::{FOLDERID_Desktop, FOLDERID_LocalAppData, KF_FLAG_DEFAULT};
use windows_sys::Win32::UI::WindowsAndMessaging::{GET_WINDOW_CMD, GW_OWNER, WNDENUMPROC};
use windows_sys::core::{BOOL, GUID, HRESULT, PWSTR};

use super::locator::{Channel, Install};
use super::{KnownDirs, LaunchSpec, ProcessLookup, StopRequest};
use crate::cancel::{CancelToken, Shutdown, ShutdownCause, Signal};
use crate::domain::errors::{LaunchError, PlatformError};
use crate::domain::facts::{HostLog, PortState, ProcessStatus, WindowState};
use crate::domain::ids::{Listener, Pid, Port, ProcessIdentity, ProcessStart};
use crate::domain::paths::AUTOSTART_PORT_ENV;

const QUERY: u32 = PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE;
const MAX_ANCESTRY: usize = 64;
const CONSOLE_GRACE: Duration = Duration::from_millis(4500);
const SHELL_FOLDERS: &str = r"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";
const DEFAULT_PROGRAM_FILES: &str = r"C:\Program Files";

fn wide(text: &OsStr) -> Vec<u16> {
    text.encode_wide().chain([0]).collect()
}

fn is_code(error: &io::Error, code: u32) -> bool {
    error.raw_os_error().and_then(|raw| u32::try_from(raw).ok()) == Some(code)
}

fn open_process(pid: Pid, access: u32) -> io::Result<OwnedHandle> {
    // SAFETY: OpenProcess returns an owned process handle or null, which is exactly what HandleOrNull accepts.
    let handle = unsafe { HandleOrNull::from_raw_handle(OpenProcess(access, FALSE, pid.get())) };
    OwnedHandle::try_from(handle).map_err(|_| io::Error::last_os_error())
}

fn creation_time(process: &OwnedHandle) -> io::Result<ProcessStart> {
    let [mut creation, mut exit, mut kernel, mut user] = [FILETIME::default(); 4];
    // SAFETY: the handle is a live process handle and each pointer is to a local FILETIME.
    let ok = unsafe { GetProcessTimes(process.as_raw_handle(), &raw mut creation, &raw mut exit, &raw mut kernel, &raw mut user) };
    if ok == FALSE {
        return Err(io::Error::last_os_error());
    }
    Ok(ProcessStart::from_raw((u64::from(creation.dwHighDateTime) << 32) | u64::from(creation.dwLowDateTime)))
}

fn has_exited(process: &OwnedHandle) -> io::Result<bool> {
    // SAFETY: the handle is a live process handle with SYNCHRONIZE access, and a zero timeout never blocks.
    match unsafe { WaitForSingleObject(process.as_raw_handle(), 0) } {
        WAIT_OBJECT_0 => Ok(true),
        WAIT_TIMEOUT => Ok(false),
        _ => Err(io::Error::last_os_error()),
    }
}

fn exit_code(process: &OwnedHandle) -> Option<i64> {
    let mut code = 0_u32;
    // SAFETY: the handle is a live process handle and code is a local u32.
    let ok = unsafe { GetExitCodeProcess(process.as_raw_handle(), &raw mut code) };
    (ok != FALSE).then_some(i64::from(code))
}

fn terminate(process: &OwnedHandle) -> io::Result<()> {
    if has_exited(process)? {
        return Ok(());
    }
    // SAFETY: the handle is a live process handle opened with PROCESS_TERMINATE access.
    if unsafe { TerminateProcess(process.as_raw_handle(), 1) } != FALSE {
        return Ok(());
    }
    let error = io::Error::last_os_error();
    if has_exited(process)? { Ok(()) } else { Err(error) }
}

pub(super) fn lookup(pid: Pid) -> ProcessLookup {
    let process = match open_process(pid, QUERY) {
        Ok(process) => process,
        Err(error) if is_code(&error, ERROR_INVALID_PARAMETER) => return ProcessLookup::Missing,
        Err(error) if is_code(&error, ERROR_ACCESS_DENIED) => return ProcessLookup::Unreadable,
        Err(error) => return ProcessLookup::Failed(error),
    };
    match (has_exited(&process), creation_time(&process)) {
        (Ok(true), _) => ProcessLookup::Missing,
        (Ok(false), Ok(start)) => ProcessLookup::Found(start),
        (Err(error), _) | (_, Err(error)) => ProcessLookup::Failed(error),
    }
}

fn process_parents() -> io::Result<Vec<(u32, u32)>> {
    // SAFETY: CreateToolhelp32Snapshot returns an owned handle or INVALID_HANDLE_VALUE, which is exactly what HandleOrInvalid accepts.
    let snapshot = unsafe { HandleOrInvalid::from_raw_handle(CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)) };
    let snapshot = OwnedHandle::try_from(snapshot).map_err(|_| io::Error::last_os_error())?;
    let mut entry = PROCESSENTRY32W { dwSize: u32::try_from(size_of::<PROCESSENTRY32W>()).map_err(io::Error::other)?, ..PROCESSENTRY32W::default() };
    let mut parents = Vec::new();
    // SAFETY: snapshot is a live Toolhelp snapshot and entry is a local PROCESSENTRY32W with dwSize set.
    let mut more = unsafe { Process32FirstW(snapshot.as_raw_handle(), &raw mut entry) } != FALSE;
    while more {
        parents.push((entry.th32ProcessID, entry.th32ParentProcessID));
        // SAFETY: as for Process32FirstW above.
        more = unsafe { Process32NextW(snapshot.as_raw_handle(), &raw mut entry) } != FALSE;
    }
    Ok(parents)
}

fn open_younger(pid: u32, than: ProcessStart, access: u32) -> Option<(OwnedHandle, ProcessStart)> {
    let process = open_process(Pid::new(pid).ok()?, access).ok()?;
    let start = creation_time(&process).ok()?;
    (start.raw() >= than.raw()).then_some((process, start))
}

fn descendants(root: ProcessIdentity, parents: &[(u32, u32)]) -> Vec<(u32, OwnedHandle)> {
    let mut found = Vec::new();
    let mut seen = BTreeSet::from([root.pid.get()]);
    let mut frontier = vec![(root.pid.get(), root.start)];
    while let Some((parent, parent_start)) = frontier.pop() {
        for (pid, _) in parents.iter().filter(|(_, of)| *of == parent) {
            if !seen.insert(*pid) {
                continue;
            }
            if let Some((process, start)) = open_younger(*pid, parent_start, QUERY | PROCESS_TERMINATE) {
                frontier.push((*pid, start));
                found.push((*pid, process));
            }
        }
    }
    found
}

fn descends_from(pid: Pid, root: ProcessIdentity, parents: &BTreeMap<u32, u32>) -> bool {
    let Some((_, mut start)) = open_younger(pid.get(), root.start, QUERY) else {
        return false;
    };
    let mut current = pid.get();
    for _ in 0..MAX_ANCESTRY {
        let Some(&parent) = parents.get(&current) else {
            return false;
        };
        if parent == root.pid.get() {
            return true;
        }
        match open_younger(parent, root.start, QUERY) {
            Some((_, parent_start)) if parent_start.raw() <= start.raw() => (current, start) = (parent, parent_start),
            _ => return false,
        }
    }
    false
}

#[derive(Debug)]
pub(super) struct Launched {
    process: OwnedHandle,
    identity: ProcessIdentity,
}

pub(super) fn launch(spec: &LaunchSpec<'_>, _cancel: &CancelToken) -> Result<Launched, LaunchError> {
    let exe = &spec.target.path;
    if !exe.is_file() {
        return Err(LaunchError::NotFound { path: exe.clone() });
    }
    let mut command_line = OsString::from("\"");
    command_line.push(exe);
    command_line.push("\" /nosplash /runscript=\"_MCPSpawn\"");
    let environment = environment_block(spec.port);
    let created = match create_process(&command_line, &environment, CREATE_BREAKAWAY_FROM_JOB | CREATE_UNICODE_ENVIRONMENT) {
        Err(error) if is_code(&error, ERROR_ACCESS_DENIED) => {
            log_warn!("this router's job does not allow breakaway ({error}); starting Rhino inside the job");
            create_process(&command_line, &environment, CREATE_UNICODE_ENVIRONMENT)
        }
        other => other,
    };
    let (process, raw_pid) = created.map_err(|error| LaunchError::Os { detail: format!("CreateProcessW failed for {}: {error}", exe.display()) })?;
    match identify(&process, raw_pid) {
        Ok(identity) => Ok(Launched { process, identity }),
        Err(error) => {
            let _ = terminate(&process);
            Err(LaunchError::Os { detail: format!("{} started but could not be tracked: {error}", exe.display()) })
        }
    }
}

fn identify(process: &OwnedHandle, raw_pid: u32) -> io::Result<ProcessIdentity> {
    let pid = Pid::new(raw_pid).map_err(io::Error::other)?;
    Ok(ProcessIdentity { pid, start: creation_time(process)? })
}

fn create_process(command_line: &OsStr, environment: &[u16], flags: u32) -> io::Result<(OwnedHandle, u32)> {
    let mut command_line = wide(command_line);
    let startup = STARTUPINFOW { cb: u32::try_from(size_of::<STARTUPINFOW>()).map_err(io::Error::other)?, ..STARTUPINFOW::default() };
    let mut information = PROCESS_INFORMATION::default();
    // SAFETY: the command line is a writable NUL-terminated buffer, the environment block ends in two NULs, and both structs outlive the call.
    let created = unsafe {
        CreateProcessW(
            ptr::null(),
            command_line.as_mut_ptr(),
            ptr::null(),
            ptr::null(),
            FALSE,
            flags,
            environment.as_ptr().cast(),
            ptr::null(),
            &raw const startup,
            &raw mut information,
        )
    };
    if created == FALSE {
        return Err(io::Error::last_os_error());
    }
    // SAFETY: CreateProcessW succeeded, so both handles are open and owned by this function alone.
    let (process, thread) = unsafe { (OwnedHandle::from_raw_handle(information.hProcess), OwnedHandle::from_raw_handle(information.hThread)) };
    drop(thread);
    Ok((process, information.dwProcessId))
}

fn environment_block(port: Port) -> Vec<u16> {
    let mut variables: Vec<(OsString, OsString)> = Vec::new();
    for (name, value) in std::env::vars_os() {
        set_variable(&mut variables, name, value);
    }
    if let Some(root) = system_root() {
        for name in ["windir", "SystemRoot"] {
            let present = variables.iter().any(|(existing, value)| same_name(existing, OsStr::new(name)) && !value.is_empty());
            if !present {
                set_variable(&mut variables, name.into(), root.clone());
            }
        }
    }
    set_variable(&mut variables, AUTOSTART_PORT_ENV.into(), port.to_string().into());
    variables.sort_by(|(a, _), (b, _)| folded(a).cmp(folded(b)));
    let mut block = Vec::new();
    for (name, value) in &variables {
        block.extend(name.encode_wide());
        block.push(u16::from(b'='));
        block.extend(value.encode_wide());
        block.push(0);
    }
    block.push(0);
    block
}

fn folded(name: &OsStr) -> impl Iterator<Item = u16> + '_ {
    name.encode_wide().map(|unit| if (u16::from(b'a')..=u16::from(b'z')).contains(&unit) { unit - 32 } else { unit })
}

fn same_name(a: &OsStr, b: &OsStr) -> bool {
    folded(a).eq(folded(b))
}

fn set_variable(variables: &mut Vec<(OsString, OsString)>, name: OsString, value: OsString) {
    match variables.iter_mut().find(|(existing, _)| same_name(existing, &name)) {
        Some(entry) => entry.1 = value,
        None => variables.push((name, value)),
    }
}

fn system_root() -> Option<OsString> {
    let mut buffer = [0_u16; 260];
    let capacity = u32::try_from(buffer.len()).ok()?;
    // SAFETY: the buffer is writable for capacity UTF-16 units.
    let length = unsafe { GetSystemDirectoryW(buffer.as_mut_ptr(), capacity) };
    let length = usize::try_from(length).ok().filter(|length| *length > 0 && *length < buffer.len())?;
    let system = PathBuf::from(OsString::from_wide(buffer.get(..length)?));
    Some(system.parent()?.as_os_str().to_owned())
}

impl Launched {
    pub(super) fn pid(&self) -> Option<Pid> {
        Some(self.identity.pid)
    }

    pub(super) fn owns(&self, pid: Pid) -> bool {
        pid == self.identity.pid || process_parents().is_ok_and(|parents| descends_from(pid, self.identity, &parents.into_iter().collect()))
    }

    pub(super) fn status(&mut self) -> ProcessStatus {
        match has_exited(&self.process) {
            Ok(true) => ProcessStatus::Exited { code: exit_code(&self.process) },
            Ok(false) => ProcessStatus::Running,
            Err(_) => ProcessStatus::Unknown,
        }
    }

    pub(super) fn window(&self) -> WindowState {
        let Some(user32) = User32::get() else {
            return WindowState::Unknown;
        };
        let mut search = WindowSearch { user32, pid: self.identity.pid.get(), found: false };
        // SAFETY: search outlives EnumWindows, which hands it only to visit_window during the call.
        unsafe { (user32.enum_windows)(Some(visit_window), (&raw mut search) as LPARAM) };
        if search.found { WindowState::Shown } else { WindowState::Missing }
    }

    pub(super) fn host_log(&self) -> Option<HostLog> {
        None
    }

    pub(super) fn request_stop(&mut self) -> Result<StopRequest, PlatformError> {
        Ok(StopRequest::NeedsQuitApp)
    }

    pub(super) fn kill_tree(&mut self) -> Result<(), PlatformError> {
        let mut failures = Vec::new();
        match process_parents() {
            Ok(parents) => {
                for (pid, process) in descendants(self.identity, &parents) {
                    if let Err(error) = terminate(&process) {
                        failures.push(format!("pid {pid}: {error}"));
                    }
                }
            }
            Err(error) => failures.push(format!("listing processes failed: {error}")),
        }
        if let Err(error) = terminate(&self.process) {
            failures.push(format!("pid {}: {error}", self.identity.pid));
        }
        if failures.is_empty() { Ok(()) } else { Err(PlatformError { op: "kill the launched Rhino and its descendants", detail: failures.join("; ") }) }
    }
}

type EnumWindowsFn = unsafe extern "system" fn(WNDENUMPROC, LPARAM) -> BOOL;
type WindowThreadProcessIdFn = unsafe extern "system" fn(HWND, *mut u32) -> u32;
type IsWindowVisibleFn = unsafe extern "system" fn(HWND) -> BOOL;
type GetWindowFn = unsafe extern "system" fn(HWND, GET_WINDOW_CMD) -> HWND;
type Export = unsafe extern "system" fn() -> isize;

struct User32 {
    enum_windows: EnumWindowsFn,
    window_thread_process_id: WindowThreadProcessIdFn,
    is_window_visible: IsWindowVisibleFn,
    get_window: GetWindowFn,
}

impl User32 {
    // Loaded on first use, not linked: once user32 is in the process, console_event no longer receives logoff and shutdown events.
    fn get() -> Option<&'static User32> {
        static USER32: OnceLock<Option<User32>> = OnceLock::new();
        USER32.get_or_init(User32::load).as_ref()
    }

    fn load() -> Option<User32> {
        let name = wide(OsStr::new("user32.dll"));
        // SAFETY: user32.dll is loaded from System32 and never freed, and each export is cast to its documented signature.
        unsafe {
            let module = LoadLibraryExW(name.as_ptr(), ptr::null_mut(), LOAD_LIBRARY_SEARCH_SYSTEM32);
            if module.is_null() {
                return None;
            }
            let export = |symbol: &CStr| GetProcAddress(module, symbol.as_ptr().cast());
            Some(User32 {
                enum_windows: transmute::<Export, EnumWindowsFn>(export(c"EnumWindows")?),
                window_thread_process_id: transmute::<Export, WindowThreadProcessIdFn>(export(c"GetWindowThreadProcessId")?),
                is_window_visible: transmute::<Export, IsWindowVisibleFn>(export(c"IsWindowVisible")?),
                get_window: transmute::<Export, GetWindowFn>(export(c"GetWindow")?),
            })
        }
    }
}

struct WindowSearch {
    user32: &'static User32,
    pid: u32,
    found: bool,
}

impl WindowSearch {
    fn is_main_window(&self, window: HWND) -> bool {
        let mut owner = 0_u32;
        // SAFETY: these user32 functions accept any window handle, including a stale one, and owner is a local u32.
        unsafe {
            (self.user32.window_thread_process_id)(window, &raw mut owner);
            owner == self.pid && (self.user32.is_window_visible)(window) != FALSE && (self.user32.get_window)(window, GW_OWNER).is_null()
        }
    }
}

unsafe extern "system" fn visit_window(window: HWND, context: LPARAM) -> BOOL {
    // SAFETY: EnumWindows passes back the WindowSearch pointer that window() lent it, and nothing else touches it during the call.
    let search = unsafe { &mut *(context as *mut WindowSearch) };
    search.found = search.is_main_window(window);
    if search.found { FALSE } else { TRUE }
}

static CONSOLE_SHUTDOWN: OnceLock<Shutdown> = OnceLock::new();

pub(super) fn watch_shutdown_signals(shutdown: &Shutdown) -> Result<(), PlatformError> {
    let failure = |detail: String| PlatformError { op: "install the console control handler", detail };
    if CONSOLE_SHUTDOWN.set(shutdown.clone()).is_err() {
        return Err(failure("a handler is already installed".to_owned()));
    }
    // SAFETY: console_event is a plain function that stays valid for the life of the process.
    if unsafe { SetConsoleCtrlHandler(Some(console_event), TRUE) } == FALSE {
        return Err(failure(io::Error::last_os_error().to_string()));
    }
    Ok(())
}

extern "system" fn console_event(event: u32) -> BOOL {
    let signal = match event {
        CTRL_C_EVENT => Signal::Interrupt,
        CTRL_BREAK_EVENT => Signal::Quit,
        CTRL_CLOSE_EVENT => Signal::ConsoleClose,
        CTRL_LOGOFF_EVENT => Signal::Logoff,
        CTRL_SHUTDOWN_EVENT => Signal::SystemShutdown,
        _ => return FALSE,
    };
    let Some(shutdown) = CONSOLE_SHUTDOWN.get() else {
        return FALSE;
    };
    shutdown.trigger(ShutdownCause::Signal(signal));
    // Windows ends the process as soon as the handler returns from these events, so cleanup has to finish first.
    if matches!(signal, Signal::ConsoleClose | Signal::Logoff | Signal::SystemShutdown) {
        shutdown.wait_finished(CONSOLE_GRACE);
    }
    TRUE
}

pub(super) fn listener_state(_: Listener) -> Option<PortState> {
    None
}

pub(super) fn listener_table_state(port: Port) -> Option<PortState> {
    let ipv4 = listener_table(AF_INET).ok()?;
    if rows(&ipv4, offset_of!(MIB_TCPTABLE_OWNER_PID, table), size_of::<MIB_TCPROW_OWNER_PID>()).any(|row| ipv4_listener(row, port)) {
        return Some(PortState::Listening);
    }
    let ipv6 = listener_table(AF_INET6).ok()?;
    let listening = rows(&ipv6, offset_of!(MIB_TCP6TABLE_OWNER_PID, table), size_of::<MIB_TCP6ROW_OWNER_PID>()).any(|row| ipv6_listener(row, port));
    Some(if listening { PortState::Listening } else { PortState::Refused })
}

fn listener_table(family: u16) -> io::Result<Vec<u8>> {
    let mut buffer: Vec<u32> = vec![0; 1024];
    for _ in 0..4 {
        let mut size = u32::try_from(buffer.len().saturating_mul(4)).map_err(io::Error::other)?;
        // SAFETY: size holds the byte length of the writable buffer, whose u32 elements give the table its alignment.
        let status = unsafe { GetExtendedTcpTable(buffer.as_mut_ptr().cast(), &raw mut size, FALSE, u32::from(family), TCP_TABLE_OWNER_PID_LISTENER, 0) };
        match status {
            NO_ERROR => return Ok(buffer.iter().flat_map(|word| word.to_ne_bytes()).collect()),
            ERROR_INSUFFICIENT_BUFFER => buffer.resize(usize::try_from(size).map_err(io::Error::other)? / 4 + 64, 0),
            code => return Err(io::Error::other(format!("GetExtendedTcpTable failed with error {code}"))),
        }
    }
    Err(io::Error::other("the TCP listener table kept outgrowing its buffer"))
}

fn rows(table: &[u8], first_row: usize, row_size: usize) -> impl Iterator<Item = &[u8]> {
    let count = table.first_chunk::<4>().map_or(0, |count| u32::from_ne_bytes(*count));
    table.get(first_row..).unwrap_or_default().chunks_exact(row_size).take(usize::try_from(count).unwrap_or(0))
}

fn field<const N: usize>(row: &[u8], offset: usize) -> Option<[u8; N]> {
    row.get(offset..)?.first_chunk::<N>().copied()
}

fn ipv4_listener(row: &[u8], port: Port) -> bool {
    let local_port = field::<2>(row, offset_of!(MIB_TCPROW_OWNER_PID, dwLocalPort)).map(u16::from_be_bytes);
    let address = field::<4>(row, offset_of!(MIB_TCPROW_OWNER_PID, dwLocalAddr));
    local_port == Some(port.get()) && matches!(address, Some([0, 0, 0, 0] | [127, ..]))
}

fn ipv6_listener(row: &[u8], port: Port) -> bool {
    let local_port = field::<2>(row, offset_of!(MIB_TCP6ROW_OWNER_PID, dwLocalPort)).map(u16::from_be_bytes);
    let address = field::<16>(row, offset_of!(MIB_TCP6ROW_OWNER_PID, ucLocalAddr)).map(Ipv6Addr::from);
    local_port == Some(port.get()) && address.is_some_and(|address| address.is_unspecified() || address.is_loopback())
}

fn shell_folder(value: &str) -> Option<PathBuf> {
    let key = wide(OsStr::new(SHELL_FOLDERS));
    let value = wide(OsStr::new(value));
    let mut buffer = vec![0_u16; 512];
    for _ in 0..4 {
        let mut size = u32::try_from(buffer.len().saturating_mul(2)).ok()?;
        // SAFETY: key and value are NUL-terminated, and size holds the byte length of the writable buffer.
        let status =
            unsafe { RegGetValueW(HKEY_CURRENT_USER, key.as_ptr(), value.as_ptr(), RRF_RT_REG_SZ, ptr::null_mut(), buffer.as_mut_ptr().cast(), &raw mut size) };
        match status {
            ERROR_SUCCESS => {
                let length = buffer.iter().position(|unit| *unit == 0).unwrap_or(buffer.len());
                let path = buffer.get(..length)?;
                // RegGetValueW expands %VAR% with this process's environment, which a sandboxed client may have stripped.
                return (!path.is_empty() && !path.contains(&u16::from(b'%'))).then(|| PathBuf::from(OsString::from_wide(path)));
            }
            ERROR_MORE_DATA => buffer.resize(usize::try_from(size).ok()? / 2 + 1, 0),
            _ => return None,
        }
    }
    None
}

fn env_dir(name: &str) -> Option<PathBuf> {
    std::env::var_os(name).filter(|value| !value.is_empty()).map(PathBuf::from)
}

pub(super) fn app_data_dir() -> Option<PathBuf> {
    shell_folder("AppData").or_else(|| env_dir("APPDATA"))
}

pub(super) fn known_dirs() -> KnownDirs {
    KnownDirs {
        home: std::env::home_dir(),
        desktop: known_folder(&FOLDERID_Desktop).or_else(|| env_dir("USERPROFILE").map(|profile| profile.join("Desktop"))),
        local_app_data: known_folder(&FOLDERID_LocalAppData).or_else(|| env_dir("LOCALAPPDATA")),
    }
}

fn known_folder(id: &GUID) -> Option<PathBuf> {
    let shell32 = Shell32::get()?;
    let mut path: PWSTR = ptr::null_mut();
    // SAFETY: id is a live GUID, a null token asks for the current user, and path is a local out pointer.
    let status = unsafe { (shell32.known_folder_path)(id, KF_FLAG_DEFAULT.cast_unsigned(), ptr::null_mut(), &raw mut path) };
    let folder = if status >= 0 && !path.is_null() {
        // SAFETY: on success path points at a NUL-terminated UTF-16 string that stays valid until it is freed below.
        let units = unsafe { slice::from_raw_parts(path.cast_const(), usize::try_from(lstrlenW(path.cast_const())).unwrap_or(0)) };
        Some(PathBuf::from(OsString::from_wide(units)))
    } else {
        None
    };
    // SAFETY: the caller frees this buffer whether or not the call succeeded, and CoTaskMemFree accepts null.
    unsafe { (shell32.task_mem_free)(path.cast_const().cast()) };
    folder.filter(|folder| !folder.as_os_str().is_empty())
}

type KnownFolderPathFn = unsafe extern "system" fn(*const GUID, u32, HANDLE, *mut PWSTR) -> HRESULT;
type TaskMemFreeFn = unsafe extern "system" fn(*const c_void);

struct Shell32 {
    known_folder_path: KnownFolderPathFn,
    task_mem_free: TaskMemFreeFn,
}

impl Shell32 {
    // Loaded on first use, not linked, for the same reason as user32: shell32 brings user32 in with it.
    fn get() -> Option<&'static Shell32> {
        static SHELL32: OnceLock<Option<Shell32>> = OnceLock::new();
        SHELL32.get_or_init(Shell32::load).as_ref()
    }

    fn load() -> Option<Shell32> {
        let known_folder_path = system_export("shell32.dll", c"SHGetKnownFolderPath")?;
        let task_mem_free = system_export("ole32.dll", c"CoTaskMemFree")?;
        // SAFETY: each export is cast to its documented signature.
        unsafe {
            Some(Shell32 {
                known_folder_path: transmute::<Export, KnownFolderPathFn>(known_folder_path),
                task_mem_free: transmute::<Export, TaskMemFreeFn>(task_mem_free),
            })
        }
    }
}

fn system_export(module: &str, symbol: &CStr) -> Option<Export> {
    let name = wide(OsStr::new(module));
    // SAFETY: name and symbol are NUL-terminated, and the module comes from System32 and is never freed, so the export stays valid.
    unsafe {
        let module = LoadLibraryExW(name.as_ptr(), ptr::null_mut(), LOAD_LIBRARY_SEARCH_SYSTEM32);
        if module.is_null() { None } else { GetProcAddress(module, symbol.as_ptr().cast()) }
    }
}

pub(super) fn installs() -> Vec<Install> {
    let program_files = env_dir("ProgramFiles").unwrap_or_else(|| PathBuf::from(DEFAULT_PROGRAM_FILES));
    let Ok(entries) = fs::read_dir(program_files) else {
        return Vec::new();
    };
    entries
        .flatten()
        .filter_map(|entry| {
            let name = entry.file_name().into_string().ok()?;
            let major = rhino_major(&name)?;
            let path = entry.path().join("System").join("Rhino.exe");
            let metadata = fs::metadata(&path).ok().filter(fs::Metadata::is_file)?;
            Some(Install { major, channel: Channel::from_name(&name), modified: metadata.modified().ok(), path })
        })
        .collect()
}

fn rhino_major(folder: &str) -> Option<u32> {
    let (product, rest) = folder.split_once(' ')?;
    if !product.eq_ignore_ascii_case("rhino") || folder.to_ascii_uppercase().contains("SDK") {
        return None;
    }
    let digits: String = rest.chars().take_while(char::is_ascii_digit).collect();
    digits.parse().ok()
}

pub(super) fn launchable(path: &Path) -> Option<PathBuf> {
    path.is_file().then(|| path.to_path_buf())
}
