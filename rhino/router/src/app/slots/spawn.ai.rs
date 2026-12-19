use std::collections::HashSet;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use rusqlite::Connection;

use super::SlotManager;
use super::close::{CLOSE_LISTENER_TIMEOUT, stop_now};
use super::probe;
use super::refresh::Depth;
use super::registry::{LaunchKey, OwnListener, Registry, Role, Starting, lock};
use crate::app::diagnose::{self, StartupContext};
use crate::cancel::{CancelToken, deadline_after};
use crate::domain::errors::{LaunchError, SpawnError, StoreError};
use crate::domain::facts::{Liveness, PortHolder, PortState, StartupFacts};
use crate::domain::ids::{Listener, Pid, Port, SlotId, UnixMillis};
use crate::domain::listener_file::ListenerFileKind;
use crate::domain::row::RowState;
use crate::domain::slot::Slot;
use crate::domain::version::{RequestedVersion, RhinoVersion, SlotVersion};
use crate::infra::platform::{self, LaunchSpec, LaunchTarget, LaunchedProcess};
use crate::infra::store::routers::{self, LaunchRecord};
use crate::infra::store::{names, rows, writes};

const FIRST_CHILD_PORT: u16 = 10600;
const LAST_CHILD_PORT: u16 = 64999;
// The plugin gives each new listener the highest port of its Rhino plus one, so a leader leaves the next ports free for its followers.
const CHILD_PORT_STRIDE: usize = 20;
const STARTUP_POLL: Duration = Duration::from_millis(250);

struct Reservation {
    id: SlotId,
    port: Port,
    started_at: UnixMillis,
}

enum Announced {
    Owned(Listener),
    Foreign(Pid),
    Nothing,
}

impl SlotManager {
    pub(super) fn resolve(&self, requested: Option<RequestedVersion>) -> Result<(RhinoVersion, LaunchTarget), SpawnError> {
        let installed = self.parts.locator.resolvable();
        let requested = requested.unwrap_or_else(|| self.parts.default_version.choose_default(&installed));
        match requested.known().and_then(|version| self.parts.locator.resolve(version).map(|target| (version, target))) {
            Some(resolved) => Ok(resolved),
            None => Err(SpawnError::NotInstalled { requested, installed }),
        }
    }

    pub(super) fn spawn_resolved(&self, version: RhinoVersion, target: &LaunchTarget, cancel: &CancelToken) -> Result<Slot, SpawnError> {
        if self.registry().is_closed() {
            return Err(SpawnError::Cancelled);
        }
        self.refresh(Depth::Reap, cancel)?;
        if cfg!(target_os = "macos")
            && let Some((key, via)) = self.lead_to_follow(version, cancel)?
        {
            return self.follow(key, via, version, cancel);
        }
        self.lead(version, target, cancel)
    }

    fn lead_to_follow(&self, version: RhinoVersion, cancel: &CancelToken) -> Result<Option<(LaunchKey, Listener)>, SpawnError> {
        loop {
            {
                let registry = self.registry();
                let lead = registry
                    .launches
                    .iter()
                    .filter(|launch| launch.version.is_compatible(version))
                    .find_map(|launch| launch.listeners.iter().min_by_key(|own| own.started_at).map(|own| (launch.key, own.listener)));
                if lead.is_some() || !registry.leader_starting(version.family()) {
                    return Ok(lead);
                }
            }
            cancel.sleep(STARTUP_POLL).map_err(|_| SpawnError::Cancelled)?;
        }
    }

    fn lead(&self, version: RhinoVersion, target: &LaunchTarget, cancel: &CancelToken) -> Result<Slot, SpawnError> {
        let reservation = self.reserve(version, cancel)?;
        let outcome = self.start(&reservation, version, target, cancel);
        if outcome.is_err() {
            self.abandon(&reservation.id);
        }
        outcome
    }

    fn reserve(&self, version: RhinoVersion, cancel: &CancelToken) -> Result<Reservation, SpawnError> {
        let in_use: HashSet<Port> = self.parts.store.read(rows::ports)?.into_iter().collect();
        for raw in (FIRST_CHILD_PORT..=LAST_CHILD_PORT).step_by(CHILD_PORT_STRIDE) {
            cancel.check().map_err(|_| SpawnError::Cancelled)?;
            let Ok(port) = Port::new(raw) else {
                continue;
            };
            if in_use.contains(&port) || probe::port(port) != PortState::Refused {
                continue;
            }
            if let Some(reservation) = self.claim_port(version, port, cancel)? {
                return Ok(reservation);
            }
        }
        Err(SpawnError::NoFreePort)
    }

    fn claim_port(&self, version: RhinoVersion, port: Port, cancel: &CancelToken) -> Result<Option<Reservation>, SpawnError> {
        let mut registry = self.registry();
        if registry.is_closed() {
            return Err(SpawnError::Cancelled);
        }
        let me = self.me();
        let started_at = UnixMillis::now();
        let claimed = self.parts.store.immediate(|connection| {
            if rows::port_taken(connection, port)? {
                return Ok(None);
            }
            let role = Role::Leader { port, launch: None, pid: None };
            let starting = Starting { id: names::allocate(connection)?, version, role, started_at, cancel: cancel.clone() };
            writes::insert(connection, &starting.row(me))?;
            Ok(Some(starting))
        })?;
        Ok(claimed.map(|starting| {
            let reservation = Reservation { id: starting.id.clone(), port, started_at };
            registry.starting.push(starting);
            reservation
        }))
    }

    fn start(&self, reservation: &Reservation, version: RhinoVersion, target: &LaunchTarget, cancel: &CancelToken) -> Result<Slot, SpawnError> {
        let logs = self.parts.home.logs();
        let spec = LaunchSpec { target, port: reservation.port, slot: &reservation.id, logs_dir: &logs };
        let process = Arc::new(Mutex::new(self.launch(&spec, version, cancel)?));
        self.register_launch(&reservation.id, version, &process)?;
        let deadline = deadline_after(self.parts.startup_timeout);
        let mut recorded = None;
        loop {
            // Not held across record_launched_pid: refresh takes the registry, then process locks.
            let pid = lock(&process).pid();
            if let Some(pid) = pid.filter(|pid| recorded != Some(*pid)) {
                self.record_launched_pid(&reservation.id, pid)?;
                recorded = Some(pid);
            }
            match self.announcement_on(reservation, &process) {
                Announced::Owned(listener) => return self.finish_lead(reservation, version, listener),
                Announced::Foreign(holder) => return Err(self.startup_failure(reservation, version, &process, Some(holder), cancel)),
                Announced::Nothing => {}
            }
            if lock(&process).has_exited() || Instant::now() >= deadline {
                return Err(self.startup_failure(reservation, version, &process, None, cancel));
            }
            cancel.sleep(STARTUP_POLL).map_err(|_| SpawnError::Cancelled)?;
        }
    }

    fn launch(&self, spec: &LaunchSpec<'_>, version: RhinoVersion, cancel: &CancelToken) -> Result<LaunchedProcess, SpawnError> {
        match platform::launch(spec, cancel) {
            // A Rhino this router launched whose last document closed would otherwise block every later launch of that bundle.
            Err(LaunchError::AlreadyRunning { pid: Some(pid) }) if self.stop_idle_launch(pid) => platform::launch(spec, cancel),
            launched => launched,
        }
        .map_err(|error| launch_failure(version, error))
    }

    fn register_launch(&self, id: &SlotId, version: RhinoVersion, process: &Arc<Mutex<LaunchedProcess>>) -> Result<(), SpawnError> {
        let mut registry = self.registry();
        let key = registry.add_launch(version, Arc::clone(process));
        if let Some(Starting { role: Role::Leader { launch, .. }, .. }) = registry.starting_mut(id) {
            *launch = Some(key);
        }
        if registry.is_closed() { Err(SpawnError::Cancelled) } else { Ok(()) }
    }

    fn record_launched_pid(&self, id: &SlotId, pid: Pid) -> Result<(), SpawnError> {
        let mut registry = self.registry();
        let me = self.me();
        self.parts.store.immediate(|connection| {
            writes::set_launching_pid(connection, id, me, pid)?;
            routers::record_launch(connection, LaunchRecord { pid, router: me })
        })?;
        let key = match registry.starting_mut(id) {
            Some(Starting { role: Role::Leader { launch, pid: recorded, .. }, .. }) => {
                *recorded = Some(pid);
                *launch
            }
            Some(Starting { role: Role::Follower { .. }, .. }) | None => None,
        };
        if let Some(launch) = key.and_then(|key| registry.launch_mut(key)) {
            launch.record_pid(pid);
        }
        Ok(())
    }

    fn announcement_on(&self, reservation: &Reservation, process: &Mutex<LaunchedProcess>) -> Announced {
        let Ok(files) = self.listeners.scan() else {
            return Announced::Nothing;
        };
        for file in files.iter().filter(|file| file.kind() == ListenerFileKind::Announcement) {
            let Ok(notice) = &file.notice else {
                continue;
            };
            if notice.listener.port != reservation.port || self.listeners.departed(notice.listener) {
                continue;
            }
            if lock(process).owns(notice.listener.pid) {
                return Announced::Owned(notice.listener);
            }
            let fresh = file.modified.is_some_and(|modified| UnixMillis::from_system_time(modified) >= reservation.started_at);
            if fresh && platform::liveness(notice.listener.pid) != Liveness::Gone {
                return Announced::Foreign(notice.listener.pid);
            }
        }
        Announced::Nothing
    }

    fn startup_failure(
        &self,
        reservation: &Reservation,
        version: RhinoVersion,
        process: &Mutex<LaunchedProcess>,
        announced_by: Option<Pid>,
        cancel: &CancelToken,
    ) -> SpawnError {
        let (pid, status, window, host_log) = {
            let mut process = lock(process);
            (process.pid(), process.status(), process.window(), process.host_log())
        };
        let launched_listens = pid.is_some_and(|pid| platform::listener_state(Listener { pid, port: reservation.port }) == Some(PortState::Listening));
        let holder = match announced_by {
            Some(pid) => PortHolder::Foreign { pid: Some(pid) },
            None if launched_listens => PortHolder::Launched,
            None if probe::port(reservation.port) == PortState::Listening => PortHolder::Foreign { pid: None },
            None => PortHolder::Nobody,
        };
        let facts = StartupFacts { pid, status, window, host_log, holder };
        let context =
            StartupContext { version, port: reservation.port, waited: UnixMillis::now().since(reservation.started_at), launched_at: reservation.started_at };
        diagnose::startup_failure(&context, &facts, &self.parts.crash, cancel)
    }

    fn finish_lead(&self, reservation: &Reservation, version: RhinoVersion, listener: Listener) -> Result<Slot, SpawnError> {
        let mut registry = self.registry();
        let key = registry.starting(&reservation.id).filter(|starting| !starting.cancel.is_cancelled()).and_then(|starting| starting.role.launch());
        let Some(key) = key else {
            return Err(SpawnError::Cancelled);
        };
        let own =
            self.parts.store.immediate(|connection| self.take_ready(connection, &mut registry, &reservation.id, version, listener, reservation.started_at))?;
        Ok(self.register_ready(&mut registry, key, &reservation.id, own))
    }

    fn take_ready(
        &self,
        connection: &Connection,
        registry: &mut Registry,
        id: &SlotId,
        version: RhinoVersion,
        listener: Listener,
        started_at: UnixMillis,
    ) -> Result<OwnListener, StoreError> {
        let me = self.me();
        let rows = self.read_rows(connection, registry)?;
        routers::record_launch(connection, LaunchRecord { pid: listener.pid, router: me })?;
        if let Some(twin) = rows.iter().find(|row| row.state == RowState::Ready(listener)) {
            writes::claim(connection, &twin.id, listener, me, &SlotVersion::Known(version))?;
            if twin.id != *id {
                writes::delete_launching(connection, id, me)?;
            }
            return Ok(OwnListener { id: twin.id.clone(), listener, version, started_at: twin.started_at });
        }
        if writes::mark_ready(connection, id, me, listener)? {
            return Ok(OwnListener { id: id.clone(), listener, version, started_at });
        }
        let id = if names::taken(connection, id.as_str())? { names::allocate(connection)? } else { id.clone() };
        let own = OwnListener { id, listener, version, started_at };
        writes::insert(connection, &own.row(me))?;
        Ok(own)
    }

    fn register_ready(&self, registry: &mut Registry, key: LaunchKey, reserved: &SlotId, own: OwnListener) -> Slot {
        registry.remove_starting(reserved);
        let slot = own.slot(self.me());
        registry.remember(own.id.clone(), own.listener);
        if let Some(launch) = registry.launch_mut(key) {
            launch.add_listener(own);
        }
        log_info!("Slot '{}' is ready: Rhino {} on {}", slot.id, slot.version, slot.listener);
        slot
    }

    fn abandon(&self, id: &SlotId) {
        let process = {
            let registry = self.registry();
            let key = registry.starting(id).and_then(|starting| match starting.role {
                Role::Leader { launch, .. } => launch,
                Role::Follower { .. } => None,
            });
            key.and_then(|key| registry.launch(key)).map(|launch| Arc::clone(&launch.process))
        };
        if let Some(process) = &process {
            stop_now(process);
        }
        let mut registry = self.registry();
        let Some(starting) = registry.remove_starting(id) else {
            return;
        };
        let launch = match starting.role {
            Role::Leader { launch, .. } => launch.and_then(|key| registry.remove_launch(key)),
            Role::Follower { .. } => None,
        };
        let me = self.me();
        let cleaned = self.parts.store.immediate(|connection| {
            writes::delete_launching(connection, id, me)?;
            match &launch {
                Some(launch) => self.delete_launch_rows(connection, launch),
                None => Ok(()),
            }
        });
        if let Err(error) = cleaned
            && !registry.is_closed()
        {
            log_warn!("Could not remove the launching slot '{id}': {error}");
        }
    }

    fn follow(&self, key: LaunchKey, via: Listener, version: RhinoVersion, cancel: &CancelToken) -> Result<Slot, SpawnError> {
        let id = self.reserve_follower(key, version, cancel)?;
        let started_at = UnixMillis::now();
        let outcome = match self.parts.client.spawn_listener(via.port, self.parts.startup_timeout) {
            Ok(port) => {
                let listener = Listener { pid: via.pid, port };
                let finished = self.finish_follow(&id, key, version, listener, started_at);
                if matches!(finished, Err(SpawnError::Cancelled)) {
                    self.close_unwanted(via, listener);
                }
                finished
            }
            // A listener the plugin opens after a timeout is taken as this router's slot by a later refresh: nothing tells it from a document the user opened meanwhile, which closing would discard.
            Err(error) => Err(SpawnError::Listener { version, via, error }),
        };
        if outcome.is_err() {
            self.abandon(&id);
        }
        outcome
    }

    fn reserve_follower(&self, key: LaunchKey, version: RhinoVersion, cancel: &CancelToken) -> Result<SlotId, SpawnError> {
        let mut registry = self.registry();
        if registry.is_closed() {
            return Err(SpawnError::Cancelled);
        }
        let me = self.me();
        let started_at = UnixMillis::now();
        let starting = self.parts.store.immediate(|connection| {
            let starting = Starting { id: names::allocate(connection)?, version, role: Role::Follower { launch: key }, started_at, cancel: cancel.clone() };
            writes::insert(connection, &starting.row(me))?;
            Ok(starting)
        })?;
        let id = starting.id.clone();
        registry.starting.push(starting);
        Ok(id)
    }

    fn finish_follow(&self, id: &SlotId, key: LaunchKey, version: RhinoVersion, listener: Listener, started_at: UnixMillis) -> Result<Slot, SpawnError> {
        let mut registry = self.registry();
        if registry.starting(id).is_none_or(|starting| starting.cancel.is_cancelled()) {
            return Err(SpawnError::Cancelled);
        }
        let own = self.parts.store.immediate(|connection| self.take_ready(connection, &mut registry, id, version, listener, started_at))?;
        Ok(self.register_ready(&mut registry, key, id, own))
    }

    fn close_unwanted(&self, via: Listener, listener: Listener) {
        match self.parts.client.close_listener(via.port, listener.port, CLOSE_LISTENER_TIMEOUT) {
            Ok(_) => {
                if let Err(error) = self.listeners.remove_file_of(listener, ListenerFileKind::Announcement) {
                    log_debug!("Could not delete the announcement of {listener}: {error}");
                }
            }
            Err(error) => log_warn!("Could not close {listener}, opened for a spawn that was cancelled: {error}"),
        }
    }
}

fn launch_failure(version: RhinoVersion, error: LaunchError) -> SpawnError {
    match error {
        LaunchError::AlreadyRunning { pid } => SpawnError::AlreadyRunning { version, pid },
        LaunchError::NotFound { .. } | LaunchError::Os { .. } => SpawnError::Launch { version, detail: error.to_string() },
    }
}
