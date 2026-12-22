use std::collections::{HashMap, HashSet};
use std::mem;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};

use crate::cancel::CancelToken;
use crate::domain::errors::SpawnError;
use crate::domain::ids::{Listener, Pid, Port, SlotId, UnixMillis};
use crate::domain::row::{RowState, SlotRow};
use crate::domain::slot::{Slot, SlotOrigin};
use crate::domain::version::{Family, RhinoVersion, SlotVersion};
use crate::infra::platform::LaunchedProcess;

pub(super) fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) struct LaunchKey(u64);

#[derive(Debug)]
pub(super) struct Launch {
    pub key: LaunchKey,
    pub version: RhinoVersion,
    pub process: Arc<Mutex<LaunchedProcess>>,
    pub pids: Vec<Pid>,
    pub listeners: Vec<OwnListener>,
    pub foreign: Vec<Listener>,
}

impl Launch {
    pub fn owns(&self, pid: Pid) -> bool {
        lock(&self.process).owns(pid)
    }

    pub fn has_exited(&self) -> bool {
        lock(&self.process).has_exited()
    }

    pub fn record_pid(&mut self, pid: Pid) {
        if !self.pids.contains(&pid) {
            self.pids.push(pid);
        }
    }

    pub fn add_listener(&mut self, own: OwnListener) {
        self.record_pid(own.listener.pid);
        self.listeners.push(own);
    }
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub(super) struct OwnListener {
    pub id: SlotId,
    pub listener: Listener,
    pub version: RhinoVersion,
    pub started_at: UnixMillis,
}

impl OwnListener {
    pub fn slot(&self, owner: Pid) -> Slot {
        Slot {
            id: self.id.clone(),
            version: SlotVersion::Known(self.version),
            listener: self.listener,
            origin: SlotOrigin::Spawned,
            owner,
            started_at: self.started_at,
        }
    }

    pub fn row(&self, owner: Pid) -> SlotRow {
        SlotRow {
            id: self.id.clone(),
            version: SlotVersion::Known(self.version),
            state: RowState::Ready(self.listener),
            origin: SlotOrigin::Spawned,
            started_at: self.started_at,
            owner,
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum Role {
    Leader { port: Port, launch: Option<LaunchKey>, pid: Option<Pid> },
    Follower { launch: LaunchKey },
}

impl Role {
    pub fn launch(self) -> Option<LaunchKey> {
        match self {
            Role::Leader { launch, .. } => launch,
            Role::Follower { launch } => Some(launch),
        }
    }
}

#[derive(Debug)]
pub(super) struct Starting {
    pub id: SlotId,
    pub version: RhinoVersion,
    pub role: Role,
    pub started_at: UnixMillis,
    pub cancel: CancelToken,
}

impl Starting {
    pub fn row(&self, owner: Pid) -> SlotRow {
        let port = match self.role {
            Role::Leader { port, .. } => Some(port),
            Role::Follower { .. } => None,
        };
        SlotRow {
            id: self.id.clone(),
            version: SlotVersion::Known(self.version),
            state: RowState::Launching { port },
            origin: SlotOrigin::Spawned,
            started_at: self.started_at,
            owner,
        }
    }
}

#[derive(Debug)]
pub(super) struct Flight {
    pub family: Family,
    outcome: Mutex<Option<Result<Slot, SpawnError>>>,
}

impl Flight {
    pub fn new(family: Family) -> Flight {
        Flight { family, outcome: Mutex::new(None) }
    }

    pub fn finish(&self, outcome: Result<Slot, SpawnError>) {
        lock(&self.outcome).get_or_insert(outcome);
    }

    pub fn outcome(&self) -> Option<Result<Slot, SpawnError>> {
        lock(&self.outcome).clone()
    }
}

#[derive(Debug, Default)]
pub(super) struct Registry {
    pub launches: Vec<Launch>,
    pub starting: Vec<Starting>,
    pub flights: Vec<Arc<Flight>>,
    sticky: Option<Listener>,
    seen: HashMap<SlotId, Listener>,
    closed: bool,
    warned: HashSet<String>,
    next_key: u64,
}

impl Registry {
    pub fn is_closed(&self) -> bool {
        self.closed
    }

    pub fn close(&mut self) -> bool {
        !mem::replace(&mut self.closed, true)
    }

    pub fn add_launch(&mut self, version: RhinoVersion, process: Arc<Mutex<LaunchedProcess>>) -> LaunchKey {
        let key = LaunchKey(self.next_key);
        self.next_key = self.next_key.saturating_add(1);
        self.launches.push(Launch { key, version, process, pids: Vec::new(), listeners: Vec::new(), foreign: Vec::new() });
        key
    }

    pub fn launch(&self, key: LaunchKey) -> Option<&Launch> {
        self.launches.iter().find(|launch| launch.key == key)
    }

    pub fn launch_mut(&mut self, key: LaunchKey) -> Option<&mut Launch> {
        self.launches.iter_mut().find(|launch| launch.key == key)
    }

    pub fn remove_launch(&mut self, key: LaunchKey) -> Option<Launch> {
        let index = self.launches.iter().position(|launch| launch.key == key)?;
        let launch = self.launches.remove(index);
        if self.sticky.is_some_and(|sticky| launch.listeners.iter().any(|own| own.listener == sticky)) {
            self.sticky = None;
        }
        Some(launch)
    }

    pub fn launch_owning(&self, pid: Pid) -> Option<LaunchKey> {
        self.launches.iter().find(|launch| launch.owns(pid)).map(|launch| launch.key)
    }

    pub fn own(&self, id: &SlotId) -> Option<(&Launch, &OwnListener)> {
        self.launches.iter().find_map(|launch| launch.listeners.iter().find(|own| own.id == *id).map(|own| (launch, own)))
    }

    pub fn own_by_listener(&self, listener: Listener) -> Option<&OwnListener> {
        self.launches.iter().flat_map(|launch| &launch.listeners).find(|own| own.listener == listener)
    }

    pub fn forget_listener(&mut self, listener: Listener) {
        for launch in &mut self.launches {
            launch.listeners.retain(|own| own.listener != listener);
        }
        if self.sticky == Some(listener) {
            self.sticky = None;
        }
    }

    pub fn sticky(&self) -> Option<Listener> {
        self.sticky
    }

    pub fn stick_to(&mut self, listener: Listener) {
        self.sticky = Some(listener);
    }

    pub fn seen(&self, id: &SlotId) -> Option<Listener> {
        self.seen.get(id).copied()
    }

    pub fn remember(&mut self, id: SlotId, listener: Listener) {
        self.seen.insert(id, listener);
    }

    pub fn remember_first(&mut self, id: &SlotId, listener: Listener) {
        self.seen.entry(id.clone()).or_insert(listener);
    }

    pub fn names_seen_on(&self, listener: Listener) -> impl Iterator<Item = &SlotId> {
        self.seen.iter().filter(move |(_, seen)| **seen == listener).map(|(id, _)| id)
    }

    pub fn starting(&self, id: &SlotId) -> Option<&Starting> {
        self.starting.iter().find(|starting| starting.id == *id)
    }

    pub fn starting_mut(&mut self, id: &SlotId) -> Option<&mut Starting> {
        self.starting.iter_mut().find(|starting| starting.id == *id)
    }

    pub fn remove_starting(&mut self, id: &SlotId) -> Option<Starting> {
        let index = self.starting.iter().position(|starting| starting.id == *id)?;
        Some(self.starting.remove(index))
    }

    pub fn busy(&self, key: LaunchKey) -> bool {
        self.starting.iter().any(|starting| starting.role.launch() == Some(key))
    }

    pub fn leader_starting(&self, family: Family) -> bool {
        self.starting.iter().any(|starting| matches!(starting.role, Role::Leader { .. }) && starting.version.family() == family)
    }

    pub fn warn_once(&mut self, message: String) {
        if !self.warned.contains(&message) {
            log_warn!("{message}");
            self.warned.insert(message);
        }
    }
}
