use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime};

use super::refresh::{Depth, View, displaced_by};
use super::registry::Flight;
use super::{SlotManager, Target, probe};
use crate::cancel::{CancelToken, deadline_after};
use crate::domain::envelope::AutoSpawned;
use crate::domain::errors::{CallError, Recovery, SpawnContext, SpawnError, SpawnFailure};
use crate::domain::facts::{FailureFacts, FailureKind, Liveness, PortState};
use crate::domain::ids::{Listener, SlotId};
use crate::domain::row::SlotRow;
use crate::domain::slot::Slot;
use crate::domain::tool::PluginTool;
use crate::domain::version::{RequestedVersion, RhinoVersion};
use crate::infra::platform;
use crate::infra::store::writes;

const FLIGHT_POLL: Duration = Duration::from_millis(100);
// A crashing Rhino closes its sockets a moment before it leaves the process table; without this wait a crash reads as listener_gone.
const EXIT_SETTLE: Duration = Duration::from_secs(1);
const SETTLE_POLL: Duration = Duration::from_millis(50);

enum Flighted {
    Leads(Arc<Flight>),
    Joins(Arc<Flight>),
    Ready(Slot),
}

impl SlotManager {
    pub(super) fn target_named(&self, tool: PluginTool, name: &str, cancel: &CancelToken) -> Result<Target, CallError> {
        let not_found = || CallError::SlotNotFound { slot: name.to_owned() };
        let id = SlotId::parse(name).map_err(|_| not_found())?;
        let view = self.refresh(Depth::Sync, cancel).map_err(CallError::Store)?;
        let slot = {
            let registry = self.registry();
            let slot = registry.own(&id).map(|(_, own)| own.slot(self.me())).or_else(|| view.row(&id).and_then(SlotRow::ready)).ok_or_else(not_found)?;
            if registry.seen(&id).is_some_and(|seen| seen != slot.listener) {
                return Err(not_found());
            }
            slot
        };
        if let Some(pin) = tool.version_pin().filter(|pin| !slot.version.satisfies(*pin)) {
            return Err(CallError::WrongVersion { tool, pin, slot: id, version: slot.version });
        }
        if self.lost_port(&slot) {
            return Err(not_found());
        }
        let mut registry = self.registry();
        registry.stick_to(slot.listener);
        registry.remember(id, slot.listener);
        Ok(Target { slot, recovery: Recovery::Explicit, auto_spawned: None })
    }

    fn lost_port(&self, slot: &Slot) -> bool {
        let observed = SystemTime::now();
        let newest = self.listeners.newest_announcement_on(slot.listener.port).unwrap_or_else(|error| {
            log_debug!("Could not read the listeners directory {}: {error}", self.listeners.path().display());
            None
        });
        let Some(holder) = displaced_by(slot.listener, slot.started_at, newest) else {
            return false;
        };
        log_info!("Slot '{}' ({}) closed its listener; pid {holder} now listens on port {}", slot.id, slot.listener, slot.listener.port);
        self.prune(slot.listener, observed);
        true
    }

    pub(super) fn target_default(&self, tool: PluginTool, cancel: &CancelToken) -> Result<Target, CallError> {
        let view = self.refresh(Depth::Scan, cancel).map_err(CallError::Store)?;
        let pin = tool.version_pin();
        for slot in self.ladder(&view, pin) {
            if self.still_serving(&slot) {
                self.stick_to(&slot);
                return Ok(Target { slot, recovery: Recovery::Slotless, auto_spawned: None });
            }
        }
        self.auto_spawn(tool, pin, cancel)
    }

    pub fn settle_failure(&self, slot: &Slot, cancel: &CancelToken) -> FailureFacts {
        let listener = slot.listener;
        let observed = SystemTime::now();
        let deadline = deadline_after(EXIT_SETTLE);
        let mut facts = self.facts_of(listener);
        while facts.classify() == FailureKind::ListenerGone && Instant::now() < deadline && cancel.sleep(SETTLE_POLL).is_ok() {
            // A refused listener stays gone; probing again could meet another process that has bound the freed port meanwhile.
            facts = FailureFacts { departed: self.listeners.departed(listener), process: platform::liveness(listener.pid), ..facts };
        }
        if facts.classify().prunes() {
            self.prune(listener, observed);
        }
        facts
    }

    fn facts_of(&self, listener: Listener) -> FailureFacts {
        FailureFacts { departed: self.listeners.departed(listener), process: platform::liveness(listener.pid), port: probe::listener(listener) }
    }

    fn ladder(&self, view: &View, pin: Option<RhinoVersion>) -> Vec<Slot> {
        let me = self.me();
        let registry = self.registry();
        let ready = view.ready();
        let sticky = registry.sticky().and_then(|listener| {
            registry.own_by_listener(listener).map(|own| own.slot(me)).or_else(|| ready.iter().find(|slot| slot.listener == listener).cloned())
        });
        let adopted = ready.iter().filter(|slot| slot.is_adopted());
        let own = ready.iter().filter(|slot| !slot.is_adopted() && slot.owner == me);
        sticky.into_iter().chain(adopted.cloned()).chain(own.cloned()).filter(|slot| pin.is_none_or(|pin| slot.version.satisfies(pin))).collect()
    }

    fn still_serving(&self, slot: &Slot) -> bool {
        let observed = SystemTime::now();
        let serving = platform::liveness(slot.listener.pid) != Liveness::Gone && probe::listener(slot.listener) != PortState::Refused;
        if !serving {
            log_info!("Slot '{}' ({}) no longer answers; looking further", slot.id, slot.listener);
            self.prune(slot.listener, observed);
        }
        serving
    }

    fn stick_to(&self, slot: &Slot) {
        let mut registry = self.registry();
        registry.stick_to(slot.listener);
        registry.remember_first(&slot.id, slot.listener);
    }

    fn prune(&self, listener: Listener, observed: SystemTime) {
        {
            let mut registry = self.registry();
            if let Err(error) = self.parts.store.immediate(|connection| writes::delete_listener(connection, listener)) {
                log_warn!("Could not prune the slot of {listener}: {error}");
            }
            registry.forget_listener(listener);
        }
        self.forget_announcement(listener, observed);
    }

    fn auto_spawn(&self, tool: PluginTool, pin: Option<RhinoVersion>, cancel: &CancelToken) -> Result<Target, CallError> {
        let failure = |error: SpawnError| CallError::Spawn(SpawnFailure { error, context: SpawnContext::AutoSpawn { tool } });
        let (version, target) = self.resolve(pin.map(RequestedVersion::Known)).map_err(failure)?;
        let (outcome, led) = match self.flight_for(version) {
            Flighted::Ready(slot) => (Ok(slot), false),
            Flighted::Leads(flight) => {
                let lease = FlightLease { manager: self, flight };
                // Joined calls wait on this spawn, so only shutdown may cancel it, not this caller.
                let outcome = self.spawn_resolved(version, &target, &self.root.child());
                lease.flight.finish(outcome.clone());
                (outcome, true)
            }
            Flighted::Joins(flight) => (landing(&flight, cancel), false),
        };
        let slot = outcome.map_err(failure)?;
        self.stick_to(&slot);
        let auto_spawned = led.then(|| AutoSpawned::new(&slot, tool));
        Ok(Target { slot, recovery: Recovery::Slotless, auto_spawned })
    }

    fn flight_for(&self, version: RhinoVersion) -> Flighted {
        let mut registry = self.registry();
        let family = version.family();
        if let Some(flight) = registry.flights.iter().find(|flight| flight.family == family) {
            return Flighted::Joins(Arc::clone(flight));
        }
        if let Some(own) = registry.launches.iter().flat_map(|launch| &launch.listeners).find(|own| own.version.family() == family) {
            return Flighted::Ready(own.slot(self.me()));
        }
        let flight = Arc::new(Flight::new(family));
        registry.flights.push(Arc::clone(&flight));
        Flighted::Leads(flight)
    }
}

fn landing(flight: &Flight, cancel: &CancelToken) -> Result<Slot, SpawnError> {
    loop {
        if let Some(outcome) = flight.outcome() {
            return outcome;
        }
        cancel.sleep(FLIGHT_POLL).map_err(|_| SpawnError::Cancelled)?;
    }
}

struct FlightLease<'a> {
    manager: &'a SlotManager,
    flight: Arc<Flight>,
}

impl Drop for FlightLease<'_> {
    fn drop(&mut self) {
        self.flight.finish(Err(SpawnError::Cancelled));
        self.manager.registry().flights.retain(|flight| !Arc::ptr_eq(flight, &self.flight));
    }
}
