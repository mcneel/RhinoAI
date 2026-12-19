#[path = "close.ai.rs"]
mod close;
#[path = "probe.ai.rs"]
mod probe;
#[path = "refresh.ai.rs"]
mod refresh;
#[path = "registry.ai.rs"]
mod registry;
#[path = "spawn.ai.rs"]
mod spawn;
#[path = "target.ai.rs"]
mod target;

use std::sync::{Mutex, MutexGuard};
use std::time::Duration;

use crate::cancel::CancelToken;
use crate::domain::envelope::AutoSpawned;
use crate::domain::errors::{CallError, Recovery, SpawnError, StoreError};
use crate::domain::ids::{Pid, ProcessIdentity};
use crate::domain::paths::HomePaths;
use crate::domain::slot::{Slot, SlotArg};
use crate::domain::tool::PluginTool;
use crate::domain::version::RequestedVersion;
use crate::infra::crash::CrashFinder;
use crate::infra::listeners::ListenerDir;
use crate::infra::platform::Locator;
use crate::infra::rhino::RhinoClient;
use crate::infra::store::Store;
use refresh::Depth;
use registry::Registry;

#[derive(Debug)]
pub struct SlotManagerParts {
    pub router: ProcessIdentity,
    pub home: HomePaths,
    pub store: Store,
    pub locator: Locator,
    pub client: RhinoClient,
    pub crash: CrashFinder,
    pub startup_timeout: Duration,
    pub default_version: RequestedVersion,
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct Target {
    pub slot: Slot,
    pub recovery: Recovery,
    pub auto_spawned: Option<AutoSpawned>,
}

#[derive(Debug)]
pub struct SlotManager {
    parts: SlotManagerParts,
    listeners: ListenerDir,
    registry: Mutex<Registry>,
    root: CancelToken,
}

impl SlotManager {
    pub fn new(parts: SlotManagerParts) -> SlotManager {
        let listeners = ListenerDir::new(parts.home.listeners());
        SlotManager { parts, listeners, registry: Mutex::default(), root: CancelToken::new() }
    }

    pub fn warm_up(&self, cancel: &CancelToken) {
        if let Err(error) = self.refresh(Depth::Reap, cancel) {
            log_warn!("Warm-up could not read the router state database: {error}");
        }
    }

    pub fn list(&self, cancel: &CancelToken) -> Result<Vec<Slot>, StoreError> {
        let slots = self.refresh(Depth::Reap, cancel)?.ready();
        let mut registry = self.registry();
        for slot in &slots {
            registry.remember_first(&slot.id, slot.listener);
        }
        Ok(slots)
    }

    pub fn spawn(&self, version: Option<RequestedVersion>, cancel: &CancelToken) -> Result<Slot, SpawnError> {
        let (version, target) = self.resolve(version)?;
        self.spawn_resolved(version, &target, &cancel.child())
    }

    pub fn target(&self, tool: PluginTool, slot: SlotArg, cancel: &CancelToken) -> Result<Target, CallError> {
        match slot {
            SlotArg::Named(name) => self.target_named(tool, &name, cancel),
            SlotArg::Omitted => self.target_default(tool, cancel),
        }
    }

    fn me(&self) -> Pid {
        self.parts.router.pid
    }

    fn registry(&self) -> MutexGuard<'_, Registry> {
        registry::lock(&self.registry)
    }
}
