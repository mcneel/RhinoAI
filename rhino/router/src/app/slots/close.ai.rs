use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use std::{slice, thread};

use super::SlotManager;
use super::refresh::Depth;
use super::registry::{LaunchKey, lock};
use crate::cancel::{CancelToken, deadline_after};
use crate::domain::errors::CloseError;
use crate::domain::ids::{Listener, Pid, SlotId};
use crate::domain::listener_file::ListenerFileKind;
use crate::domain::slot::SlotOrigin;
use crate::infra::platform::{LaunchedProcess, StopRequest};
use crate::infra::store::{routers, writes};

pub(super) const CLOSE_LISTENER_TIMEOUT: Duration = Duration::from_secs(30);
const EXIT_WAIT: Duration = Duration::from_secs(15);
const KILL_WAIT: Duration = Duration::from_secs(5);
const CANCEL_WAIT: Duration = Duration::from_secs(10);
const WAIT_SLICE: Duration = Duration::from_millis(100);
const EXIT_POLL: Duration = Duration::from_millis(50);
const SHUTDOWN_STORE_SHARE: Duration = Duration::from_millis(600);

enum OwnClose {
    Listener { via: Listener, listener: Listener },
    Process { key: LaunchKey, process: Arc<Mutex<LaunchedProcess>>, listener: Listener },
}

impl SlotManager {
    pub fn close(&self, name: &str, cancel: &CancelToken) -> Result<(), CloseError> {
        let not_found = || CloseError::NotFound { slot: name.to_owned() };
        let id = SlotId::parse(name).map_err(|_| not_found())?;
        let view = self.refresh(Depth::Sync, cancel)?;
        if self.cancel_starting(&id) {
            self.wait_for_starting(&id, cancel);
            return Ok(());
        }
        match self.own_close(&id) {
            Some(OwnClose::Listener { via, listener }) => return self.close_listener(&id, via, listener),
            Some(OwnClose::Process { key, process, listener }) => return self.stop_process(&id, key, &process, listener, cancel),
            None => {}
        }
        let row = view.row(&id).ok_or_else(not_found)?;
        match row.origin {
            SlotOrigin::Adopted => Err(CloseError::Adopted { slot: id }),
            SlotOrigin::Spawned => Err(CloseError::OtherSession { slot: id, router: row.owner }),
        }
    }

    pub fn close_all(&self, budget: Duration) {
        let deadline = deadline_after(budget);
        let cleanup_by = deadline.checked_sub(SHUTDOWN_STORE_SHARE).unwrap_or_else(Instant::now);
        // Before the registry: a thread waiting on a state.db that another process keeps locked holds the registry until its wait ends.
        self.parts.store.hurry();
        {
            let mut registry = self.registry();
            if !registry.close() {
                return;
            }
            self.root.cancel();
            for starting in &registry.starting {
                starting.cancel.cancel();
            }
        }
        if let Err(error) = self.refresh(Depth::Sync, &CancelToken::new()) {
            log_warn!("Could not re-read the router state database before stopping Rhinos: {error}");
        }
        let processes: Vec<Arc<Mutex<LaunchedProcess>>> =
            self.registry().launches.iter().filter(|launch| launch.foreign.is_empty()).map(|launch| Arc::clone(&launch.process)).collect();
        stop_all(&processes, cleanup_by);
        self.wait_for_spawns(cleanup_by);
        self.forget_everything();
        if let Err(error) = self.parts.store.close() {
            log_warn!("Could not close the router state database cleanly: {error}");
        }
    }

    fn cancel_starting(&self, id: &SlotId) -> bool {
        let registry = self.registry();
        let starting = registry.starting(id);
        if let Some(starting) = starting {
            starting.cancel.cancel();
        }
        starting.is_some()
    }

    fn wait_for_starting(&self, id: &SlotId, cancel: &CancelToken) {
        let deadline = deadline_after(CANCEL_WAIT);
        while self.registry().starting(id).is_some() && Instant::now() < deadline {
            if cancel.sleep(WAIT_SLICE).is_err() {
                return;
            }
        }
    }

    fn own_close(&self, id: &SlotId) -> Option<OwnClose> {
        let registry = self.registry();
        let (launch, own) = registry.own(id)?;
        let sibling = launch.listeners.iter().find(|other| other.id != *id).map(|other| other.listener).or_else(|| launch.foreign.first().copied());
        Some(match sibling {
            Some(via) => OwnClose::Listener { via, listener: own.listener },
            None => OwnClose::Process { key: launch.key, process: Arc::clone(&launch.process), listener: own.listener },
        })
    }

    fn close_listener(&self, id: &SlotId, via: Listener, listener: Listener) -> Result<(), CloseError> {
        if let Err(error) = self.parts.client.close_listener(via.port, listener.port, CLOSE_LISTENER_TIMEOUT) {
            return Err(CloseError::Failed { slot: id.clone(), detail: error.to_string() });
        }
        {
            let mut registry = self.registry();
            self.parts.store.immediate(|connection| writes::delete_ready(connection, id, listener))?;
            registry.forget_listener(listener);
        }
        if let Err(error) = self.listeners.remove_file_of(listener, ListenerFileKind::Announcement) {
            log_debug!("Could not delete the announcement of {listener}: {error}");
        }
        log_info!("Closed slot '{id}' ({listener}); its Rhino keeps its other documents");
        Ok(())
    }

    fn stop_process(
        &self,
        id: &SlotId,
        key: LaunchKey,
        process: &Arc<Mutex<LaunchedProcess>>,
        listener: Listener,
        cancel: &CancelToken,
    ) -> Result<(), CloseError> {
        let deadline = deadline_after(EXIT_WAIT);
        let request = lock(process).request_stop();
        let asked_to_stop = match request {
            Ok(StopRequest::NeedsQuitApp) => match self.parts.client.quit_app(listener.port, EXIT_WAIT) {
                Ok(()) => true,
                Err(error) => {
                    log_debug!("_router_quit_app to {listener} failed: {error}");
                    false
                }
            },
            Ok(StopRequest::Signalled) => true,
            Err(error) => {
                log_warn!("Could not ask Rhino (pid {}) to stop: {error}", listener.pid);
                false
            }
        };
        let exited = asked_to_stop && wait_for_exit(process, deadline, Some(cancel));
        if !exited && !kill_until_exited(slice::from_ref(process), deadline_after(KILL_WAIT)) {
            return Err(CloseError::Failed { slot: id.clone(), detail: format!("Rhino (pid {}) was still running after it was killed", listener.pid) });
        }
        let mut registry = self.registry();
        if let Some(launch) = registry.launch(key) {
            self.parts.store.immediate(|connection| self.delete_launch_rows(connection, launch))?;
        }
        registry.remove_launch(key);
        log_info!("Closed slot '{id}' and stopped its Rhino (pid {})", listener.pid);
        Ok(())
    }

    pub(super) fn stop_idle_launch(&self, pid: Pid) -> bool {
        let idle = {
            let registry = self.registry();
            registry
                .launches
                .iter()
                .find(|launch| launch.listeners.is_empty() && launch.foreign.is_empty() && !registry.busy(launch.key) && launch.owns(pid))
                .map(|launch| (launch.key, Arc::clone(&launch.process)))
        };
        let Some((key, process)) = idle else {
            return false;
        };
        if !kill_until_exited(slice::from_ref(&process), deadline_after(KILL_WAIT)) {
            return false;
        }
        let mut registry = self.registry();
        if let Some(launch) = registry.remove_launch(key)
            && let Err(error) = self.parts.store.immediate(|connection| self.delete_launch_rows(connection, &launch))
        {
            log_warn!("Could not remove the records of Rhino (pid {pid}) from the state database: {error}");
        }
        log_info!("Stopped Rhino (pid {pid}), which this router launched and which no longer has a document with a listener, so a new one can start");
        true
    }

    fn wait_for_spawns(&self, deadline: Instant) {
        while !self.registry().starting.is_empty() && Instant::now() < deadline {
            thread::sleep(WAIT_SLICE.min(deadline.saturating_duration_since(Instant::now())));
        }
    }

    fn forget_everything(&self) {
        let me = self.me();
        let registry = self.registry();
        let forgotten = self.parts.store.immediate(|connection| {
            for launch in &registry.launches {
                let stopped = launch.foreign.is_empty() && launch.has_exited();
                for own in &launch.listeners {
                    if stopped {
                        writes::delete_ready(connection, &own.id, own.listener)?;
                    } else {
                        writes::rehome(connection, &own.id, own.listener, me)?;
                    }
                }
            }
            for starting in &registry.starting {
                writes::delete_launching(connection, &starting.id, me)?;
            }
            routers::forget(connection, me)
        });
        if let Err(error) = forgotten {
            log_warn!("Could not remove this router's slots from the state database: {error}");
        }
    }
}

pub(super) fn stop_now(process: &Arc<Mutex<LaunchedProcess>>) {
    kill_until_exited(slice::from_ref(process), deadline_after(KILL_WAIT));
}

fn stop_all(processes: &[Arc<Mutex<LaunchedProcess>>], deadline: Instant) {
    if cfg!(target_os = "linux") {
        for process in processes {
            if let Err(error) = lock(process).request_stop() {
                log_warn!("Could not ask a Rhino host to stop: {error}");
            }
        }
        let grace = deadline_after(deadline.saturating_duration_since(Instant::now()) / 2);
        for process in processes {
            wait_for_exit(process, grace, None);
        }
    }
    kill_until_exited(processes, deadline);
}

// Killing again on every poll also stops a Rhino that appears after the first kill, as one can when a macOS launch is cancelled inside open.
fn kill_until_exited(processes: &[Arc<Mutex<LaunchedProcess>>], deadline: Instant) -> bool {
    loop {
        let running: Vec<&Arc<Mutex<LaunchedProcess>>> = processes.iter().filter(|process| !has_exited(process)).collect();
        if running.is_empty() {
            return true;
        }
        let failures: Vec<_> = running.iter().filter_map(|process| lock(process).kill_tree().err()).collect();
        if Instant::now() >= deadline {
            for error in &failures {
                log_warn!("Could not stop a Rhino this router launched: {error}");
            }
            if failures.is_empty() {
                log_warn!("{} Rhino(s) this router launched were still running after they were killed", running.len());
            }
            return false;
        }
        thread::sleep(EXIT_POLL.min(deadline.saturating_duration_since(Instant::now())));
    }
}

// Sleeps without the process lock, which refresh needs while it holds the registry and a state.db write transaction.
fn wait_for_exit(process: &Mutex<LaunchedProcess>, deadline: Instant, cancel: Option<&CancelToken>) -> bool {
    loop {
        if has_exited(process) {
            return true;
        }
        let pause = deadline_after(EXIT_POLL).min(deadline);
        if Instant::now() >= deadline {
            return false;
        }
        match cancel {
            Some(cancel) if cancel.sleep_until(pause).is_err() => return false,
            Some(_) => {}
            None => thread::sleep(pause.saturating_duration_since(Instant::now())),
        }
    }
}

fn has_exited(process: &Mutex<LaunchedProcess>) -> bool {
    lock(process).has_exited()
}
