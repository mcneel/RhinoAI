use std::fmt;
use std::path::PathBuf;
use std::time::Duration;

use super::crash::CrashReport;
use super::envelope::{ErrorCode, ToolError};
use super::facts::HostLog;
use super::ids::{Listener, Pid, Port, SlotId};
use super::plugin::{ControlError, ControlTool, PluginCallError, ReplyProblem};
use super::text::{BODY_CHARS, DETAIL_CHARS, ID_CHARS, JsonKind, excerpt};
use super::tool::PluginTool;
use super::version::{RequestedVersion, RhinoVersion, SlotVersion};

const DIALOG_HINT: &str =
    " The Rhino window may be showing a license, EULA, or update dialog. Check it. If the rh-mcp plugin isn't loaded, install it and retry.";
const TOKEN_HINT: &str = " An unlicensed host does not load RhinoAI: set RHINO_TOKEN in the router's environment and retry.";

fn tool_error(code: ErrorCode, message: &impl fmt::Display, crash_report: Option<&CrashReport>) -> ToolError {
    ToolError { code, message: message.to_string(), crash_report: crash_report.map(|report| report.path.clone()) }
}

struct Names<'a, T>(&'a [T]);

impl<T: fmt::Display> fmt::Display for Names<'_, T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        if self.0.is_empty() {
            return f.write_str("none");
        }
        for (index, name) in self.0.iter().enumerate() {
            if index > 0 {
                f.write_str(", ")?;
            }
            write!(f, "{name}")?;
        }
        Ok(())
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum Recovery {
    Explicit,
    Slotless,
}

impl Recovery {
    pub fn next_step(self) -> &'static str {
        match self {
            Recovery::Explicit => "Call spawn_slot to start a new one.",
            Recovery::Slotless => "Retry this call to auto-spawn another Rhino.",
        }
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum ArgumentError {
    NotAnObject { got: JsonKind },
    Missing { name: &'static str },
    WrongType { name: &'static str, expected: &'static str, got: JsonKind },
}

impl ArgumentError {
    pub fn code(&self) -> ErrorCode {
        ErrorCode::InvalidArgument
    }

    pub fn to_tool_error(&self) -> ToolError {
        tool_error(self.code(), self, None)
    }
}

impl fmt::Display for ArgumentError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            ArgumentError::NotAnObject { got } => write!(f, "Tool arguments must be a JSON object, not {got}."),
            ArgumentError::Missing { name } => write!(f, "Missing required argument `{name}`."),
            ArgumentError::WrongType { name, expected, got } => write!(f, "Argument `{name}` must be {expected}, not {got}."),
        }
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum StoreError {
    Open { path: PathBuf, detail: String },
    Busy { detail: String },
    Sql { detail: String },
}

impl StoreError {
    pub fn code(&self) -> ErrorCode {
        ErrorCode::StateError
    }

    pub fn to_tool_error(&self) -> ToolError {
        tool_error(self.code(), self, None)
    }
}

impl fmt::Display for StoreError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            StoreError::Open { path, detail } => {
                write!(f, "Could not open the router state database {}: {}", path.display(), excerpt(detail, DETAIL_CHARS))
            }
            StoreError::Busy { detail } => write!(f, "The router state database stayed locked by another process: {}", excerpt(detail, DETAIL_CHARS)),
            StoreError::Sql { detail } => write!(f, "Router state database error: {}", excerpt(detail, DETAIL_CHARS)),
        }
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum LaunchError {
    NotFound { path: PathBuf },
    AlreadyRunning { pid: Option<Pid> },
    Os { detail: String },
}

impl fmt::Display for LaunchError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            LaunchError::NotFound { path } => write!(f, "{} does not exist", path.display()),
            LaunchError::AlreadyRunning { pid: Some(pid) } => write!(f, "the application is already running (pid {pid})"),
            LaunchError::AlreadyRunning { pid: None } => f.write_str("the application is already running"),
            LaunchError::Os { detail } => f.write_str(&excerpt(detail, DETAIL_CHARS)),
        }
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct PlatformError {
    pub op: &'static str,
    pub detail: String,
}

impl fmt::Display for PlatformError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{} failed: {}", self.op, excerpt(&self.detail, DETAIL_CHARS))
    }
}

impl std::error::Error for PlatformError {}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum StartupFailure {
    Exited { pid: Pid, code: Option<i64> },
    WindowWithoutBind { pid: Pid, waited: Duration },
    NoWindow { pid: Pid },
    NoBind { pid: Option<Pid>, waited: Duration },
    Unannounced { pid: Pid, waited: Duration },
    HostExited { pid: Pid, code: Option<i64>, log: Option<HostLog> },
    HostNoBind { pid: Pid, waited: Duration, log: Option<HostLog> },
}

struct ExitCode(Option<i64>);

impl fmt::Display for ExitCode {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self.0 {
            Some(code) => write!(f, "exited with code {code}"),
            None => f.write_str("exited"),
        }
    }
}

struct LogPath<'a>(Option<&'a HostLog>);

impl fmt::Display for LogPath<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self.0 {
            Some(log) => write!(f, " Log: {}", log.path.display()),
            None => Ok(()),
        }
    }
}

fn write_startup(f: &mut fmt::Formatter<'_>, version: RhinoVersion, port: Port, failure: &StartupFailure) -> fmt::Result {
    match failure {
        StartupFailure::Exited { pid, code } => write!(
            f,
            "Rhino {version} (pid {pid}) {} before binding port {port}. Possible causes: startup crash, missing runtime dependency, license/EULA refused, plugin load failure.",
            ExitCode(*code)
        ),
        StartupFailure::WindowWithoutBind { pid, waited } => write!(
            f,
            "Rhino {version} (pid {pid}) has a main window but did not bind port {port} within {}s. Possible causes: license/EULA dialog blocking, plugin failed to load, runscript stuck.{DIALOG_HINT}",
            waited.as_secs()
        ),
        StartupFailure::NoWindow { pid } => write!(
            f,
            "Rhino {version} (pid {pid}) is running but never created a main window. Likely the router was launched from a process context without interactive-desktop access (IDE extension host, service, or session-0). Try launching the router from a regular terminal to confirm."
        ),
        StartupFailure::NoBind { pid, waited } => {
            write!(f, "Rhino {version}")?;
            if let Some(pid) = pid {
                write!(f, " (pid {pid})")?;
            }
            write!(
                f,
                " did not bind port {port} within {}s. Possible causes: plugin missing, plugin failed to init, license dialog, slow disk.{DIALOG_HINT}",
                waited.as_secs()
            )
        }
        StartupFailure::Unannounced { pid, waited } => write!(
            f,
            "Rhino {version} (pid {pid}) listened on port {port} but did not announce itself within {}s, so the router stopped it. Possible causes: Rhino sees another RHINO_MCP_HOME than the router, or the plugin could not write its announcement.",
            waited.as_secs()
        ),
        StartupFailure::HostExited { pid, code, log } => {
            let line = log.as_ref().and_then(|log| log.last_stderr_line.as_deref()).map_or_else(|| "no output".into(), |line| excerpt(line, DETAIL_CHARS));
            write!(
                f,
                "rhino-mcp-host for Rhino {version} (pid {pid}) {} before binding port {port}: {line}.{}{TOKEN_HINT}",
                ExitCode(*code),
                LogPath(log.as_ref())
            )
        }
        StartupFailure::HostNoBind { pid, waited, log } => write!(
            f,
            "rhino-mcp-host for Rhino {version} (pid {pid}) did not bind port {port} within {}s.{}{TOKEN_HINT}",
            waited.as_secs(),
            LogPath(log.as_ref())
        ),
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum SpawnError {
    NotInstalled { requested: RequestedVersion, installed: Vec<RhinoVersion> },
    AlreadyRunning { version: RhinoVersion, pid: Option<Pid> },
    Launch { version: RhinoVersion, detail: String },
    Startup { version: RhinoVersion, port: Port, failure: StartupFailure, crash_report: Option<CrashReport> },
    PortTaken { version: RhinoVersion, port: Port, holder: Option<Pid> },
    NoFreePort,
    Listener { version: RhinoVersion, via: Listener, error: ControlError },
    Cancelled,
    Store(StoreError),
}

impl SpawnError {
    pub fn code(&self) -> ErrorCode {
        match self {
            SpawnError::NotInstalled { .. } => ErrorCode::RhinoNotInstalled,
            SpawnError::AlreadyRunning { .. } => ErrorCode::RhinoAlreadyRunning,
            SpawnError::Launch { .. } | SpawnError::PortTaken { .. } | SpawnError::NoFreePort => ErrorCode::SpawnFailed,
            SpawnError::Startup { .. } => ErrorCode::StartupTimeout,
            SpawnError::Listener { error, .. } => match error {
                ControlError::Call(PluginCallError::Connection { .. } | PluginCallError::Status { .. }) => ErrorCode::ExistingRhinoUnreachable,
                ControlError::Call(PluginCallError::Timeout { .. }) => ErrorCode::StartupTimeout,
                ControlError::Call(PluginCallError::TooLarge { .. } | PluginCallError::Reply(_))
                | ControlError::Refused { .. }
                | ControlError::Unexpected { .. } => ErrorCode::SpawnFailed,
            },
            SpawnError::Cancelled => ErrorCode::Cancelled,
            SpawnError::Store(error) => error.code(),
        }
    }

    pub fn crash_report(&self) -> Option<&CrashReport> {
        match self {
            SpawnError::Startup { crash_report, .. } => crash_report.as_ref(),
            _ => None,
        }
    }
}

impl From<StoreError> for SpawnError {
    fn from(error: StoreError) -> Self {
        SpawnError::Store(error)
    }
}

impl fmt::Display for SpawnError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            SpawnError::NotInstalled { requested, installed } => {
                write!(f, "Could not locate Rhino executable for version '{requested}'. Installed versions found: {}.", Names(installed))
            }
            SpawnError::AlreadyRunning { version, pid } => {
                write!(f, "Rhino {version} is already running")?;
                if let Some(pid) = pid {
                    write!(f, " (pid {pid})")?;
                }
                f.write_str(" and macOS runs one copy of an installed Rhino, so the router cannot launch another. Use its slot from list_slots if it has one, or ask the user to quit it and retry.")
            }
            SpawnError::Launch { version, detail } => write!(f, "Could not launch Rhino {version}: {}", excerpt(detail, DETAIL_CHARS)),
            SpawnError::Startup { version, port, failure, .. } => write_startup(f, *version, *port, failure),
            SpawnError::PortTaken { version, port, holder } => {
                write!(f, "Port {port}, reserved for Rhino {version}, was taken by another process")?;
                if let Some(holder) = holder {
                    write!(f, " (pid {holder})")?;
                }
                f.write_str(" before Rhino announced itself on it. The router stopped nothing; retry to use another port.")
            }
            SpawnError::NoFreePort => f.write_str("No free ports available in spawn range."),
            SpawnError::Listener { version, via, error } => {
                let tool = ControlTool::SpawnListener;
                match error {
                    ControlError::Call(PluginCallError::Connection { detail }) => write!(
                        f,
                        "Tried to reach Rhino {version} (pid {}) on port {} to open a new document, but it did not respond ({}). Call spawn_slot again to launch a fresh Rhino.",
                        via.pid,
                        via.port,
                        excerpt(detail, DETAIL_CHARS)
                    ),
                    ControlError::Call(PluginCallError::Timeout { after }) => {
                        write!(f, "Rhino {version} (pid {}) on port {} did not open a new document listener within {}s.", via.pid, via.port, after.as_secs())
                    }
                    ControlError::Call(PluginCallError::Status { status, body }) => {
                        write!(f, "Control call {tool} returned HTTP {status}: {} Call spawn_slot again to launch a fresh Rhino.", excerpt(body, BODY_CHARS))
                    }
                    ControlError::Call(other) => write!(f, "Control tool {tool} failed: {other}"),
                    ControlError::Refused { message } => {
                        write!(f, "Rhino {version} (pid {}) refused to open a new listener: {}", via.pid, excerpt(message, DETAIL_CHARS))
                    }
                    ControlError::Unexpected { reply } => write!(f, "Control tool {tool} returned unexpected payload: {}", excerpt(reply, BODY_CHARS)),
                }
            }
            SpawnError::Cancelled => f.write_str("Spawn was canceled before Rhino finished starting."),
            SpawnError::Store(error) => error.fmt(f),
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum SpawnContext {
    SpawnSlot,
    AutoSpawn { tool: PluginTool },
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct SpawnFailure {
    pub error: SpawnError,
    pub context: SpawnContext,
}

impl SpawnFailure {
    pub fn code(&self) -> ErrorCode {
        self.error.code()
    }

    pub fn to_tool_error(&self) -> ToolError {
        tool_error(self.code(), self, self.error.crash_report())
    }
}

impl fmt::Display for SpawnFailure {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.error.fmt(f)?;
        match (self.context, &self.error) {
            (SpawnContext::SpawnSlot, SpawnError::NotInstalled { .. }) => {
                f.write_str(" Pass an installed version as the `version` arg, or install the requested Rhino.")
            }
            (SpawnContext::SpawnSlot, _) => Ok(()),
            (SpawnContext::AutoSpawn { tool }, _) => write!(f, " Tool call '{tool}' aborted because the default Rhino couldn't be auto-spawned."),
        }
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum CloseError {
    NotFound { slot: String },
    Adopted { slot: SlotId },
    OtherSession { slot: SlotId, router: Pid },
    Failed { slot: SlotId, detail: String },
    Store(StoreError),
}

impl CloseError {
    pub fn code(&self) -> ErrorCode {
        match self {
            CloseError::NotFound { .. } => ErrorCode::SlotNotFound,
            CloseError::Adopted { .. } => ErrorCode::CannotCloseAdopted,
            CloseError::OtherSession { .. } => ErrorCode::CannotCloseOtherSession,
            CloseError::Failed { .. } => ErrorCode::CloseFailed,
            CloseError::Store(error) => error.code(),
        }
    }

    pub fn to_tool_error(&self) -> ToolError {
        tool_error(self.code(), self, None)
    }
}

impl From<StoreError> for CloseError {
    fn from(error: StoreError) -> Self {
        CloseError::Store(error)
    }
}

impl fmt::Display for CloseError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            CloseError::NotFound { slot } => write_slot_not_found(f, slot),
            CloseError::Adopted { slot } => write!(
                f,
                "Slot '{slot}' was adopted from a user-started Rhino and cannot be closed by the router. Ask the user to close the Rhino window themselves."
            ),
            CloseError::OtherSession { slot, router } => {
                write!(f, "Slot '{slot}' was started by another agent session (router pid {router}) and can only be closed from there.")
            }
            CloseError::Failed { slot, detail } => write!(
                f,
                "Slot '{slot}' could not be closed ({}); it may still be running. Retry close_slot, or ask the user to close the Rhino window.",
                excerpt(detail, DETAIL_CHARS)
            ),
            CloseError::Store(error) => error.fmt(f),
        }
    }
}

fn write_slot_not_found(f: &mut fmt::Formatter<'_>, slot: &str) -> fmt::Result {
    write!(f, "No slot named '{}'. Call list_slots to see what is running, or spawn_slot to start one.", excerpt(slot, ID_CHARS))
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub enum CallError {
    Arguments(ArgumentError),
    InvalidSlot { got: JsonKind, live: Vec<SlotId> },
    SlotNotFound { slot: String },
    WrongVersion { tool: PluginTool, pin: RhinoVersion, slot: SlotId, version: SlotVersion },
    Spawn(SpawnFailure),
    Timeout { tool: PluginTool, slot: SlotId, after: Duration },
    TooLarge { tool: PluginTool, slot: SlotId, limit: usize },
    Closed { slot: SlotId, version: SlotVersion, tool: PluginTool, recovery: Recovery },
    Crashed { slot: SlotId, pid: Pid, version: SlotVersion, tool: PluginTool, recovery: Recovery, report: Option<CrashReport> },
    ListenerGone { slot: SlotId, pid: Pid, version: SlotVersion, tool: PluginTool, recovery: Recovery },
    Unreachable { slot: SlotId, pid: Pid, version: SlotVersion, tool: PluginTool, detail: String },
    HttpStatus { port: Port, status: u16, body: String },
    Reply { slot: SlotId, tool: PluginTool, problem: ReplyProblem },
    Store(StoreError),
}

impl CallError {
    pub fn code(&self) -> ErrorCode {
        match self {
            CallError::Arguments(_) | CallError::InvalidSlot { .. } => ErrorCode::InvalidArgument,
            CallError::SlotNotFound { .. } => ErrorCode::SlotNotFound,
            CallError::WrongVersion { .. } => ErrorCode::WrongRhinoVersion,
            CallError::Spawn(failure) => failure.code(),
            CallError::Timeout { .. } => ErrorCode::ToolTimeout,
            CallError::TooLarge { .. } => ErrorCode::ResponseTooLarge,
            CallError::Closed { .. } => ErrorCode::RhinoClosed,
            CallError::Crashed { .. } => ErrorCode::RhinoCrashed,
            CallError::ListenerGone { .. } => ErrorCode::ListenerGone,
            CallError::Unreachable { .. } => ErrorCode::ExistingRhinoUnreachable,
            CallError::HttpStatus { .. } => ErrorCode::PluginHttpError,
            CallError::Reply { .. } => ErrorCode::ToolCallFailed,
            CallError::Store(error) => error.code(),
        }
    }

    pub fn crash_report(&self) -> Option<&CrashReport> {
        match self {
            CallError::Crashed { report, .. } => report.as_ref(),
            CallError::Spawn(failure) => failure.error.crash_report(),
            _ => None,
        }
    }

    pub fn to_tool_error(&self) -> ToolError {
        tool_error(self.code(), self, self.crash_report())
    }
}

impl From<ArgumentError> for CallError {
    fn from(error: ArgumentError) -> Self {
        CallError::Arguments(error)
    }
}

impl From<StoreError> for CallError {
    fn from(error: StoreError) -> Self {
        CallError::Store(error)
    }
}

impl From<SpawnFailure> for CallError {
    fn from(failure: SpawnFailure) -> Self {
        CallError::Spawn(failure)
    }
}

impl fmt::Display for CallError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            CallError::Arguments(error) => error.fmt(f),
            CallError::InvalidSlot { got, live } => {
                write!(f, "The `slot` argument must be a slot ID string, not {got}. Running slots: {}.", Names(live))
            }
            CallError::SlotNotFound { slot } => write_slot_not_found(f, slot),
            CallError::WrongVersion { tool, pin, slot, version } => write!(
                f,
                "Tool '{tool}' only works on Rhino {pin} but slot '{slot}' is running Rhino {version}. Omit the `slot` argument to auto-spawn Rhino {pin}, or call spawn_slot with version=\"{pin}\"."
            ),
            CallError::Spawn(failure) => failure.fmt(f),
            CallError::Timeout { tool, slot, after } => {
                write!(f, "Tool '{tool}' on slot '{slot}' did not finish within {}s; it may still be running in Rhino.", after.as_secs())
            }
            CallError::TooLarge { tool, slot, limit } => {
                write!(f, "Tool '{tool}' on slot '{slot}' returned more than {limit} bytes, which the router does not forward.")
            }
            CallError::Closed { slot, version, tool, recovery } => write!(
                f,
                "Rhino slot '{slot}' (Rhino {version}) was closed (its document or the Rhino window was closed) during '{tool}'. The slot has been pruned. {}",
                recovery.next_step()
            ),
            CallError::Crashed { slot, pid, version, tool, recovery, .. } => write!(
                f,
                "Rhino slot '{slot}' (pid {pid}, Rhino {version}) is no longer running; it likely crashed mid-call to '{tool}'. The stale slot has been pruned. {}",
                recovery.next_step()
            ),
            CallError::ListenerGone { slot, pid, version, tool, recovery } => write!(
                f,
                "Rhino slot '{slot}' (pid {pid}, Rhino {version}) closed its listener during '{tool}' while the Rhino process kept running. The slot has been pruned. {}",
                recovery.next_step()
            ),
            CallError::Unreachable { slot, pid, version, tool, detail } => write!(
                f,
                "Rhino slot '{slot}' (pid {pid}, Rhino {version}) did not respond during '{tool}' ({}). Its process is still running, so the slot was kept. Retry the call.",
                excerpt(detail, DETAIL_CHARS)
            ),
            CallError::HttpStatus { port, status, body } => {
                write!(f, "Child Rhino at http://localhost:{port} returned HTTP {status}: {}", excerpt(body, BODY_CHARS))
            }
            CallError::Reply { slot, tool, problem } => match problem {
                ReplyProblem::RpcError { error } => write!(f, "Slot '{slot}' tool '{tool}' returned MCP error: {}", excerpt(error, BODY_CHARS)),
                ReplyProblem::NoResult { body } => write!(f, "Unexpected MCP response from slot '{slot}' tool '{tool}': {}", excerpt(body, BODY_CHARS)),
                ReplyProblem::SseWithoutData { body } => {
                    write!(f, "No `data:` payload in SSE response from slot '{slot}' for tool '{tool}': {}", excerpt(body, BODY_CHARS))
                }
                ReplyProblem::Empty => write!(f, "Slot '{slot}' tool '{tool}' replied with an empty body."),
                ReplyProblem::NotJson { detail, body } => write!(
                    f,
                    "Slot '{slot}' tool '{tool}' replied with a body that is not JSON ({}): {}",
                    excerpt(detail, DETAIL_CHARS),
                    excerpt(body, BODY_CHARS)
                ),
                ReplyProblem::Malformed { detail, body } => {
                    write!(f, "Slot '{slot}' tool '{tool}' returned a malformed result ({}): {}", excerpt(detail, DETAIL_CHARS), excerpt(body, BODY_CHARS))
                }
            },
            CallError::Store(error) => error.fmt(f),
        }
    }
}

#[cfg(test)]
mod tests {
    use std::time::Duration;

    use super::{CallError, CloseError, Recovery, SpawnContext, SpawnError, SpawnFailure, StartupFailure};
    use crate::domain::envelope::ErrorCode;
    use crate::domain::ids::{Pid, Port, SlotId};
    use crate::domain::tool::PluginTool;
    use crate::domain::version::{RequestedVersion, RhinoVersion, SlotVersion};

    fn slot() -> SlotId {
        SlotId::parse("aardvark").unwrap()
    }

    #[test]
    fn messages_keep_the_documented_wording() {
        let missing = SpawnFailure {
            error: SpawnError::NotInstalled { requested: RequestedVersion::parse("garbage"), installed: vec![RhinoVersion::Eight, RhinoVersion::Nine] },
            context: SpawnContext::SpawnSlot,
        };
        assert_eq!(
            missing.to_string(),
            "Could not locate Rhino executable for version 'garbage'. Installed versions found: 8, 9. Pass an installed version as the `version` arg, or install the requested Rhino."
        );
        let adopted = CloseError::Adopted { slot: slot() };
        assert_eq!(adopted.code(), ErrorCode::CannotCloseAdopted);
        assert!(adopted.to_string().contains("Rhino window"));
        let crashed = CallError::Crashed {
            slot: slot(),
            pid: Pid::new(41).unwrap(),
            version: SlotVersion::Known(RhinoVersion::Eight),
            tool: PluginTool::find("run_python").unwrap(),
            recovery: Recovery::Slotless,
            report: None,
        };
        assert_eq!(
            crashed.to_string(),
            "Rhino slot 'aardvark' (pid 41, Rhino 8) is no longer running; it likely crashed mid-call to 'run_python'. The stale slot has been pruned. Retry this call to auto-spawn another Rhino."
        );
    }

    #[test]
    fn auto_spawn_failures_keep_their_own_code_and_name_the_tool() {
        let failure = SpawnFailure {
            error: SpawnError::Startup {
                version: RhinoVersion::Eight,
                port: Port::new(10_600).unwrap(),
                failure: StartupFailure::NoBind { pid: None, waited: Duration::from_secs(120) },
                crash_report: None,
            },
            context: SpawnContext::AutoSpawn { tool: PluginTool::find("list_objects").unwrap() },
        };
        let error = CallError::from(failure).to_tool_error();
        assert_eq!(error.code, ErrorCode::StartupTimeout);
        assert!(error.message.starts_with("Rhino 8 did not bind port 10600 within 120s."));
        assert!(error.message.ends_with("Tool call 'list_objects' aborted because the default Rhino couldn't be auto-spawned."));
    }

    #[test]
    fn slot_not_found_has_one_wording_and_long_names_are_cut() {
        let close = CloseError::NotFound { slot: "x".repeat(500) }.to_string();
        let call = CallError::SlotNotFound { slot: "x".repeat(500) }.to_string();
        assert_eq!(close, call);
        assert!(close.len() < 200);
        assert!(close.contains("list_slots"));
    }
}
