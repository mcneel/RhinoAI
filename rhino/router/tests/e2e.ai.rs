#[path = "../rig/common/mod.ai.rs"]
mod common;

#[path = "e2e/adoption.ai.rs"]
mod adoption;
#[path = "e2e/dispatch.ai.rs"]
mod dispatch;
#[path = "e2e/failures.ai.rs"]
mod failures;
#[path = "e2e/multi_router.ai.rs"]
mod multi_router;
#[path = "e2e/protocol.ai.rs"]
mod protocol;
#[path = "e2e/shutdown.ai.rs"]
mod shutdown;
#[path = "e2e/slots.ai.rs"]
mod slots;
#[path = "e2e/state_db.ai.rs"]
mod state_db;
#[path = "e2e/tools_list.ai.rs"]
mod tools_list;

use std::path::PathBuf;
use std::sync::{Mutex, MutexGuard, PoisonError};
use std::time::Duration;

use common::journal::FakeLog;
use common::{Rig, RigResult, SlotView};

pub const ROUTER_EXE: &str = env!("CARGO_BIN_EXE_rhino-mcp-router");
pub const FAKE_RHINO_EXE: &str = env!("CARGO_BIN_EXE_fake-rhino");
pub const ROUTER_BIN_ENV: &str = "ROUTER_BIN";

pub const EXIT_BUDGET: Duration = Duration::from_secs(5);
pub const PROCESS_EXIT: Duration = Duration::from_secs(10);

// Routers on different homes cannot see each other's port reservations, so spawns from parallel tests take turns.
static SPAWN_GATE: Mutex<()> = Mutex::new(());

pub fn rig(label: &str) -> RigResult<Rig> {
    let router = std::env::var_os(ROUTER_BIN_ENV).filter(|path| !path.is_empty()).map_or_else(|| PathBuf::from(ROUTER_EXE), PathBuf::from);
    Rig::new(label, &router, &PathBuf::from(FAKE_RHINO_EXE))
}

pub fn spawn_gate() -> MutexGuard<'static, ()> {
    SPAWN_GATE.lock().unwrap_or_else(PoisonError::into_inner)
}

pub fn slot_of(slots: &[SlotView], pid: u32) -> Option<SlotView> {
    slots.iter().find(|slot| slot.pid == pid).cloned()
}

pub fn fake_log(rig: &Rig, pid: u32) -> RigResult<Option<FakeLog>> {
    common::journal::read(&rig.home().journals(), pid)
}
