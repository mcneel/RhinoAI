use std::time::SystemTime;

use rusqlite::Connection;

use super::SlotManager;
use super::probe;
use super::registry::{Launch, LaunchKey, OwnListener, Registry, Role};
use crate::cancel::CancelToken;
use crate::domain::errors::StoreError;
use crate::domain::facts::{Liveness, PortState};
use crate::domain::ids::{Listener, Pid, Port, SlotId, UnixMillis};
use crate::domain::listener_file::{ListenerFileKind, ListenerNotice};
use crate::domain::row::{RowState, SlotRow};
use crate::domain::slot::{Slot, SlotOrigin};
use crate::domain::version::SlotVersion;
use crate::infra::listeners::ListenerFile;
use crate::infra::platform;
use crate::infra::store::routers::{self, LaunchRecord};
use crate::infra::store::{names, rows, writes};

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Debug)]
pub(super) enum Depth {
    Sync,
    Scan,
    Reap,
}

#[derive(Debug, Default)]
pub(super) struct View {
    rows: Vec<SlotRow>,
}

impl View {
    pub fn row(&self, id: &SlotId) -> Option<&SlotRow> {
        self.rows.iter().find(|row| row.id == *id)
    }

    pub fn ready(&self) -> Vec<Slot> {
        self.rows.iter().filter_map(SlotRow::ready).collect()
    }
}

enum Candidate<'a> {
    Announcement { notice: &'a ListenerNotice, file: &'a ListenerFile },
    Row { id: SlotId, listener: Listener },
}

impl Candidate<'_> {
    fn listener(&self) -> Listener {
        match self {
            Candidate::Announcement { notice, .. } => notice.listener,
            Candidate::Row { listener, .. } => *listener,
        }
    }
}

#[derive(Default)]
struct Plan<'a> {
    view: View,
    discard: Vec<&'a ListenerFile>,
    candidates: Vec<Candidate<'a>>,
}

struct Probed<'a> {
    view: View,
    refused: Vec<&'a ListenerFile>,
    gone: Vec<Listener>,
}

impl SlotManager {
    pub(super) fn refresh(&self, depth: Depth, cancel: &CancelToken) -> Result<View, StoreError> {
        let files = if depth >= Depth::Scan { self.listener_files() } else { Vec::new() };
        let plan = {
            let mut registry = self.registry();
            self.parts.store.deferred(|connection| self.settle(connection, &mut registry, depth, &files))?
        };
        self.discard(&plan.discard);
        if plan.candidates.is_empty() || cancel.is_cancelled() {
            return Ok(plan.view);
        }
        let listeners: Vec<Listener> = plan.candidates.iter().map(Candidate::listener).collect();
        let probed_at = SystemTime::now();
        let states = probe::listeners(&listeners);
        let outcome = {
            let mut registry = self.registry();
            self.parts.store.immediate(|connection| self.apply_probes(connection, &mut registry, &plan.candidates, &states))?
        };
        self.discard(&outcome.refused);
        for listener in &outcome.gone {
            self.forget_announcement(*listener, probed_at);
        }
        Ok(outcome.view)
    }

    // Left in place, a dropped listener's announcement is taken again as soon as another process binds its port.
    pub(super) fn forget_announcement(&self, listener: Listener, observed: SystemTime) {
        if let Err(error) = self.listeners.remove_announcement_older_than(listener, observed) {
            log_debug!("Could not delete the announcement of {listener}: {error}");
        }
    }

    pub(super) fn read_rows(&self, connection: &Connection, registry: &mut Registry) -> Result<Vec<SlotRow>, StoreError> {
        let mut usable = Vec::new();
        for row in rows::all(connection)? {
            match row {
                Ok(row) => usable.push(row),
                Err(problem) => registry.warn_once(format!("Skipping a state.db row this router cannot use: {problem}")),
            }
        }
        Ok(usable)
    }

    pub(super) fn read_view(&self, connection: &Connection, registry: &mut Registry) -> Result<View, StoreError> {
        let rows = self.read_rows(connection, registry)?;
        for launch in &mut registry.launches {
            launch.foreign.clear();
        }
        for row in &rows {
            let RowState::Ready(listener) = row.state else {
                continue;
            };
            if registry.own_by_listener(listener).is_some() {
                continue;
            }
            let Some(key) = registry.launch_owning(listener.pid) else {
                continue;
            };
            if let Some(launch) = registry.launch_mut(key) {
                launch.foreign.push(listener);
            }
        }
        Ok(View { rows })
    }

    pub(super) fn delete_launch_rows(&self, connection: &Connection, launch: &Launch) -> Result<(), StoreError> {
        for own in &launch.listeners {
            writes::delete_ready(connection, &own.id, own.listener)?;
        }
        for &pid in &launch.pids {
            routers::forget_launch(connection, LaunchRecord { pid, router: self.me() })?;
        }
        Ok(())
    }

    fn settle<'a>(&self, connection: &Connection, registry: &mut Registry, depth: Depth, files: &'a [ListenerFile]) -> Result<Plan<'a>, StoreError> {
        routers::register(connection, self.parts.router)?;
        self.drop_exited_launches(connection, registry)?;
        self.rehome_dead_owners(connection, registry)?;
        let mut plan = Plan::default();
        if depth >= Depth::Scan {
            self.apply_departures(connection, registry, files, &mut plan)?;
        }
        self.restore_own_rows(connection, registry)?;
        self.claim_own_process_rows(connection, registry)?;
        if depth >= Depth::Scan {
            self.reap_displaced(connection, registry, files)?;
            self.sort_announcements(connection, registry, files, &mut plan)?;
        }
        if depth == Depth::Reap {
            self.check_ready_rows(connection, registry, &mut plan)?;
        }
        plan.view = self.read_view(connection, registry)?;
        Ok(plan)
    }

    fn drop_exited_launches(&self, connection: &Connection, registry: &mut Registry) -> Result<(), StoreError> {
        let exited: Vec<LaunchKey> =
            registry.launches.iter().filter(|launch| !registry.busy(launch.key) && launch.has_exited()).map(|launch| launch.key).collect();
        for key in exited {
            if let Some(launch) = registry.launch(key) {
                self.delete_launch_rows(connection, launch)?;
                log_info!("A Rhino {} launched by this router has exited; its slots are gone", launch.version);
            }
            registry.remove_launch(key);
        }
        Ok(())
    }

    fn rehome_dead_owners(&self, connection: &Connection, registry: &mut Registry) -> Result<(), StoreError> {
        let me = self.me();
        let rows = self.read_rows(connection, registry)?;
        let registered = routers::registered(connection)?;
        let mut owners: Vec<Pid> = rows.iter().map(|row| row.owner).chain(registered.iter().map(|router| router.pid)).filter(|owner| *owner != me).collect();
        owners.sort_unstable();
        owners.dedup();
        for owner in owners {
            let identity = registered.iter().find(|router| router.pid == owner);
            if identity.map_or_else(|| platform::liveness(owner), platform::identity_liveness) != Liveness::Gone {
                continue;
            }
            let mut kept = 0_usize;
            for row in rows.iter().filter(|row| row.owner == owner) {
                match row.state {
                    RowState::Ready(listener) => kept += usize::from(writes::rehome(connection, &row.id, listener, me)?),
                    RowState::Launching { .. } => {
                        writes::delete_launching(connection, &row.id, owner)?;
                    }
                }
            }
            routers::forget(connection, owner)?;
            if kept > 0 {
                log_info!("Router pid {owner} is gone; its {kept} slot(s) stay reachable as adopted");
            }
        }
        for row in rows.iter().filter(|row| row.owner == me) {
            match row.state {
                RowState::Ready(listener) if row.origin == SlotOrigin::Spawned && registry.own_by_listener(listener).is_none_or(|own| own.id != row.id) => {
                    writes::rehome(connection, &row.id, listener, me)?;
                }
                RowState::Launching { .. } if registry.starting(&row.id).is_none() => {
                    writes::delete_launching(connection, &row.id, me)?;
                }
                RowState::Ready(_) | RowState::Launching { .. } => {}
            }
        }
        Ok(())
    }

    fn apply_departures<'a>(&self, connection: &Connection, registry: &mut Registry, files: &'a [ListenerFile], plan: &mut Plan<'a>) -> Result<(), StoreError> {
        for departure in files.iter().filter(|file| file.kind() == ListenerFileKind::Departure) {
            plan.discard.push(departure);
            let Some(listener) = departure.listener() else {
                continue;
            };
            let announcement = files.iter().find(|file| file.kind() == ListenerFileKind::Announcement && file.listener() == Some(listener));
            if announcement.is_some_and(|announcement| is_newer(announcement.modified, departure.modified)) {
                continue;
            }
            plan.discard.extend(announcement);
            let pruned = writes::delete_listener(connection, listener)?;
            registry.forget_listener(listener);
            if pruned > 0 {
                log_info!("Pruned the slot of {listener}: its listener closed");
            }
        }
        Ok(())
    }

    fn restore_own_rows(&self, connection: &Connection, registry: &mut Registry) -> Result<(), StoreError> {
        let me = self.me();
        let rows = self.read_rows(connection, registry)?;
        let mut conflicts = Vec::new();
        for own in registry.launches.iter().flat_map(|launch| &launch.listeners) {
            match rows.iter().find(|row| row.id == own.id) {
                Some(row) if row.state == RowState::Ready(own.listener) => {
                    if row.origin != SlotOrigin::Spawned || row.owner != me {
                        writes::claim(connection, &own.id, own.listener, me, &SlotVersion::Known(own.version))?;
                    }
                }
                Some(_) => {
                    conflicts.push(format!("The state.db row '{}' now names another listener; this router keeps '{}' on {}", own.id, own.id, own.listener))
                }
                None => {
                    if rows.iter().any(|row| row.state == RowState::Ready(own.listener)) {
                        conflicts.push(format!("Another router lists {} of slot '{}' under another name", own.listener, own.id));
                    } else if names::taken(connection, own.id.as_str())? {
                        conflicts.push(format!("An unreadable state.db row holds the name of slot '{}'", own.id));
                    } else {
                        writes::insert(connection, &own.row(me))?;
                    }
                }
            }
        }
        for starting in &registry.starting {
            if !names::taken(connection, starting.id.as_str())? {
                writes::insert(connection, &starting.row(me))?;
                if let Role::Leader { pid: Some(pid), .. } = starting.role {
                    writes::set_launching_pid(connection, &starting.id, me, pid)?;
                }
            }
        }
        for conflict in conflicts {
            registry.warn_once(conflict);
        }
        Ok(())
    }

    fn claim_own_process_rows(&self, connection: &Connection, registry: &mut Registry) -> Result<(), StoreError> {
        let me = self.me();
        for row in self.read_rows(connection, registry)? {
            let RowState::Ready(listener) = row.state else {
                continue;
            };
            if row.origin != SlotOrigin::Adopted || registry.own_by_listener(listener).is_some() {
                continue;
            }
            let Some(key) = registry.launch_owning(listener.pid) else {
                continue;
            };
            if registry.busy(key) {
                continue;
            }
            let Some(launch) = registry.launch_mut(key) else {
                continue;
            };
            if writes::claim(connection, &row.id, listener, me, &SlotVersion::Known(launch.version))? {
                routers::record_launch(connection, LaunchRecord { pid: listener.pid, router: me })?;
                log_info!("Slot '{}' ({listener}) runs in a Rhino this router launched, so it is this router's slot again", row.id);
                launch.add_listener(OwnListener { id: row.id, listener, version: launch.version, started_at: row.started_at });
            }
        }
        Ok(())
    }

    fn reap_displaced(&self, connection: &Connection, registry: &mut Registry, files: &[ListenerFile]) -> Result<(), StoreError> {
        for row in self.read_rows(connection, registry)? {
            let RowState::Ready(listener) = row.state else {
                continue;
            };
            let Some(holder) = displaced_by(listener, row.started_at, newest_on(files, listener.port)) else {
                continue;
            };
            if writes::delete_ready(connection, &row.id, listener)? {
                log_info!("Reaped slot '{}': pid {holder} now listens on port {}", row.id, listener.port);
            }
            registry.forget_listener(listener);
        }
        Ok(())
    }

    fn sort_announcements<'a>(
        &self,
        connection: &Connection,
        registry: &mut Registry,
        files: &'a [ListenerFile],
        plan: &mut Plan<'a>,
    ) -> Result<(), StoreError> {
        let me = self.me();
        let rows = self.read_rows(connection, registry)?;
        let launches = routers::launches(connection)?;
        // A Rhino can announce before the Rust router launching it learns its pid; adopting then would take another session's Rhino.
        let unidentified = rows::launch_unidentified(connection)?;
        for file in files.iter().filter(|file| file.kind() == ListenerFileKind::Announcement) {
            if plan.discard.iter().any(|discarded| discarded.path == file.path) {
                continue;
            }
            let notice = match &file.notice {
                Ok(notice) => notice,
                Err(error) => {
                    if error.is_garbage() {
                        log_debug!("Deleting unreadable announcement {}: {error}", file.path.display());
                        plan.discard.push(file);
                    }
                    continue;
                }
            };
            let listener = notice.listener;
            if newest_on(files, listener.port).is_some_and(|(pid, _)| pid != listener.pid) {
                plan.discard.push(file);
                continue;
            }
            if rows.iter().any(|row| holds(row, listener)) {
                continue;
            }
            if let Some(key) = registry.launch_owning(listener.pid) {
                if !registry.busy(key) {
                    plan.candidates.push(Candidate::Announcement { notice, file });
                }
                continue;
            }
            if launches.iter().any(|launch| launch.pid == listener.pid && launch.router != me) {
                continue;
            }
            match platform::liveness(listener.pid) {
                Liveness::Gone => plan.discard.push(file),
                Liveness::Alive | Liveness::Unknown if !unidentified => plan.candidates.push(Candidate::Announcement { notice, file }),
                Liveness::Alive | Liveness::Unknown => {}
            }
        }
        Ok(())
    }

    fn take_own_listener(&self, connection: &Connection, registry: &mut Registry, key: LaunchKey, listener: Listener) -> Result<(), StoreError> {
        let me = self.me();
        if registry.busy(key) {
            return Ok(());
        }
        let Some(version) = registry.launch(key).map(|launch| launch.version) else {
            return Ok(());
        };
        let own = OwnListener { id: name_for(connection, registry, listener)?, listener, version, started_at: UnixMillis::now() };
        writes::insert(connection, &own.row(me))?;
        routers::record_launch(connection, LaunchRecord { pid: listener.pid, router: me })?;
        log_info!("Took {listener}, opened in a Rhino this router launched, as slot '{}'", own.id);
        if let Some(launch) = registry.launch_mut(key) {
            launch.add_listener(own);
        }
        Ok(())
    }

    fn check_ready_rows(&self, connection: &Connection, registry: &mut Registry, plan: &mut Plan<'_>) -> Result<(), StoreError> {
        for row in self.read_rows(connection, registry)? {
            let RowState::Ready(listener) = row.state else {
                continue;
            };
            match platform::liveness(listener.pid) {
                Liveness::Gone => {
                    if writes::delete_ready(connection, &row.id, listener)? {
                        log_info!("Reaped slot '{}': process {} is gone", row.id, listener.pid);
                    }
                    registry.forget_listener(listener);
                }
                Liveness::Alive | Liveness::Unknown => plan.candidates.push(Candidate::Row { id: row.id, listener }),
            }
        }
        Ok(())
    }

    fn apply_probes<'a>(
        &self,
        connection: &Connection,
        registry: &mut Registry,
        candidates: &[Candidate<'a>],
        states: &[PortState],
    ) -> Result<Probed<'a>, StoreError> {
        let mut refused = Vec::new();
        let mut gone = Vec::new();
        for (candidate, state) in candidates.iter().zip(states) {
            match (candidate, state) {
                (Candidate::Announcement { notice, .. }, PortState::Listening) => self.take_announced(connection, registry, notice)?,
                (Candidate::Announcement { file, .. }, PortState::Refused) => refused.push(*file),
                (Candidate::Row { id, listener }, PortState::Refused) => {
                    if writes::delete_ready(connection, id, *listener)? {
                        log_info!("Reaped slot '{id}': nothing listens on port {} any more", listener.port);
                    }
                    registry.forget_listener(*listener);
                    gone.push(*listener);
                }
                (Candidate::Announcement { .. } | Candidate::Row { .. }, PortState::Listening | PortState::Inconclusive) => {}
            }
        }
        Ok(Probed { view: self.read_view(connection, registry)?, refused, gone })
    }

    fn take_announced(&self, connection: &Connection, registry: &mut Registry, notice: &ListenerNotice) -> Result<(), StoreError> {
        let listener = notice.listener;
        if self.read_rows(connection, registry)?.iter().any(|row| holds(row, listener)) {
            return Ok(());
        }
        if let Some(key) = registry.launch_owning(listener.pid) {
            return self.take_own_listener(connection, registry, key, listener);
        }
        if routers::launches(connection)?.iter().any(|launch| launch.pid == listener.pid) || rows::launch_unidentified(connection)? {
            return Ok(());
        }
        let id = name_for(connection, registry, listener)?;
        let row = SlotRow {
            id: id.clone(),
            version: notice.version.clone(),
            state: RowState::Ready(listener),
            origin: SlotOrigin::Adopted,
            started_at: UnixMillis::now(),
            owner: self.me(),
        };
        writes::insert(connection, &row)?;
        log_info!("Adopted Rhino {} ({listener}) as slot '{id}'", notice.version);
        Ok(())
    }

    fn listener_files(&self) -> Vec<ListenerFile> {
        self.listeners.scan().unwrap_or_else(|error| {
            log_warn!("Could not read the listeners directory {}: {error}", self.listeners.path().display());
            Vec::new()
        })
    }

    fn discard(&self, files: &[&ListenerFile]) {
        for file in files {
            if let Err(error) = self.listeners.remove(file) {
                log_debug!("Could not delete {}: {error}", file.path.display());
            }
        }
    }
}

fn name_for(connection: &Connection, registry: &Registry, listener: Listener) -> Result<SlotId, StoreError> {
    for id in registry.names_seen_on(listener) {
        if !names::taken(connection, id.as_str())? {
            return Ok(id.clone());
        }
    }
    names::allocate(connection)
}

// One process listens on a port at a time, so a later announcement of the port by another live process means this listener closed.
pub(super) fn displaced_by(listener: Listener, since: UnixMillis, newest: Option<(Pid, SystemTime)>) -> Option<Pid> {
    let (holder, announced) = newest?;
    let later = UnixMillis::from_system_time(announced) > since;
    (holder != listener.pid && later && platform::liveness(holder) != Liveness::Gone).then_some(holder)
}

fn newest_on(files: &[ListenerFile], port: Port) -> Option<(Pid, SystemTime)> {
    files
        .iter()
        .filter(|file| file.kind() == ListenerFileKind::Announcement)
        .filter_map(|file| Some((file.listener()?, file.modified?)))
        .filter(|(listener, _)| listener.port == port)
        .max_by_key(|(_, modified)| *modified)
        .map(|(listener, modified)| (listener.pid, modified))
}

fn holds(row: &SlotRow, listener: Listener) -> bool {
    match row.state {
        RowState::Ready(existing) => existing == listener,
        RowState::Launching { port } => port == Some(listener.port),
    }
}

fn is_newer(left: Option<SystemTime>, right: Option<SystemTime>) -> bool {
    matches!((left, right), (Some(left), Some(right)) if left > right)
}
