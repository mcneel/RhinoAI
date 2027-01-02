use std::path::PathBuf;

use super::ids::Pid;

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum Liveness {
    Alive,
    Gone,
    Unknown,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum PortState {
    Listening,
    Refused,
    Inconclusive,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum WindowState {
    Shown,
    Missing,
    Unknown,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum ProcessStatus {
    Running,
    Exited { code: Option<i64> },
    Unknown,
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub struct HostLog {
    pub path: PathBuf,
    pub last_stderr_line: Option<String>,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum PortHolder {
    Nobody,
    Launched,
    Foreign { pid: Option<Pid> },
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub struct StartupFacts {
    pub pid: Option<Pid>,
    pub status: ProcessStatus,
    pub window: WindowState,
    pub host_log: Option<HostLog>,
    pub holder: PortHolder,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub struct FailureFacts {
    pub departed: bool,
    pub process: Liveness,
    pub port: PortState,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum FailureKind {
    Closed,
    Crashed,
    ListenerGone,
    Unreachable,
}

impl FailureFacts {
    pub fn classify(&self) -> FailureKind {
        if self.departed {
            return FailureKind::Closed;
        }
        match (self.process, self.port) {
            (Liveness::Gone, _) => FailureKind::Crashed,
            (Liveness::Alive | Liveness::Unknown, PortState::Refused) => FailureKind::ListenerGone,
            (Liveness::Alive | Liveness::Unknown, PortState::Listening | PortState::Inconclusive) => FailureKind::Unreachable,
        }
    }
}

impl FailureKind {
    pub fn prunes(self) -> bool {
        match self {
            FailureKind::Closed | FailureKind::Crashed | FailureKind::ListenerGone => true,
            FailureKind::Unreachable => false,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{FailureFacts, FailureKind, Liveness, PortState};

    #[test]
    fn only_checked_facts_decide_the_failure_kind() {
        let facts = |departed, process, port| FailureFacts { departed, process, port }.classify();
        assert_eq!(facts(true, Liveness::Alive, PortState::Listening), FailureKind::Closed);
        assert_eq!(facts(false, Liveness::Gone, PortState::Listening), FailureKind::Crashed);
        assert_eq!(facts(false, Liveness::Alive, PortState::Refused), FailureKind::ListenerGone);
        assert_eq!(facts(false, Liveness::Alive, PortState::Inconclusive), FailureKind::Unreachable);
        assert_eq!(facts(false, Liveness::Unknown, PortState::Listening), FailureKind::Unreachable);
        assert!(!FailureKind::Unreachable.prunes());
        assert!(FailureKind::ListenerGone.prunes());
    }
}
