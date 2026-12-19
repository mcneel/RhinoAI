use std::time::Duration;

use crate::cancel::CancelToken;
use crate::domain::errors::{CallError, Recovery, SpawnError, StartupFailure};
use crate::domain::facts::{FailureFacts, FailureKind, PortHolder, ProcessStatus, StartupFacts, WindowState};
use crate::domain::ids::{Pid, Port, UnixMillis};
use crate::domain::slot::Slot;
use crate::domain::tool::PluginTool;
use crate::domain::version::RhinoVersion;
use crate::infra::crash::CrashFinder;

// macOS ReportCrash writes the .ips after the process is gone: 0.7 to 5.7 s in measured Rhino 8 crashes.
const REPORT_WAIT: Duration = Duration::from_secs(10);

#[derive(Clone, Copy, Debug)]
pub struct CallContext<'a> {
    pub slot: &'a Slot,
    pub tool: PluginTool,
    pub recovery: Recovery,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub struct StartupContext {
    pub version: RhinoVersion,
    pub port: Port,
    pub waited: Duration,
    pub launched_at: UnixMillis,
}

pub fn connection_failure(context: &CallContext<'_>, detail: &str, facts: &FailureFacts, crash: &CrashFinder, cancel: &CancelToken) -> CallError {
    let CallContext { slot, tool, recovery } = *context;
    let (id, pid, version) = (slot.id.clone(), slot.listener.pid, slot.version.clone());
    match facts.classify() {
        FailureKind::Closed => CallError::Closed { slot: id, version, tool, recovery },
        FailureKind::Crashed => {
            let report = crash.find(pid, slot.started_at, REPORT_WAIT, cancel);
            CallError::Crashed { slot: id, pid, version, tool, recovery, report }
        }
        FailureKind::ListenerGone => CallError::ListenerGone { slot: id, pid, version, tool, recovery },
        FailureKind::Unreachable => CallError::Unreachable { slot: id, pid, version, tool, detail: detail.to_owned() },
    }
}

pub fn startup_failure(context: &StartupContext, facts: &StartupFacts, crash: &CrashFinder, cancel: &CancelToken) -> SpawnError {
    let StartupContext { version, port, waited, launched_at } = *context;
    if let PortHolder::Foreign { pid } = facts.holder {
        return SpawnError::PortTaken { version, port, holder: pid };
    }
    let (failure, crash_report) = match (facts.status, facts.pid, facts.holder) {
        (ProcessStatus::Exited { code }, Some(pid), _) => (exited(pid, code, facts), crash.find(pid, launched_at, REPORT_WAIT, cancel)),
        (_, Some(pid), PortHolder::Launched) => (StartupFailure::Unannounced { pid, waited }, None),
        (_, pid, _) => (never_bound(pid, waited, facts), None),
    };
    SpawnError::Startup { version, port, failure, crash_report }
}

fn exited(pid: Pid, code: Option<i64>, facts: &StartupFacts) -> StartupFailure {
    if cfg!(target_os = "linux") { StartupFailure::HostExited { pid, code, log: facts.host_log.clone() } } else { StartupFailure::Exited { pid, code } }
}

fn never_bound(pid: Option<Pid>, waited: Duration, facts: &StartupFacts) -> StartupFailure {
    match (pid, facts.status, facts.window) {
        (Some(pid), _, _) if cfg!(target_os = "linux") => StartupFailure::HostNoBind { pid, waited, log: facts.host_log.clone() },
        (Some(pid), _, WindowState::Shown) if cfg!(windows) => StartupFailure::WindowWithoutBind { pid, waited },
        // NoWindow's message asserts the process is running, so an unknown status cannot claim it.
        (Some(pid), ProcessStatus::Running, WindowState::Missing) if cfg!(windows) => StartupFailure::NoWindow { pid },
        (pid, _, _) => StartupFailure::NoBind { pid, waited },
    }
}
