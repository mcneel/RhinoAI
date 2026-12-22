#![allow(dead_code, unused_imports, reason = "each rig crate uses a different subset")]

#[path = "error.ai.rs"]
mod error;
#[path = "files.ai.rs"]
pub mod files;
#[path = "home.ai.rs"]
mod home;
#[path = "journal.ai.rs"]
pub mod journal;
#[path = "net.ai.rs"]
pub mod net;
#[path = "process.ai.rs"]
pub mod process;
#[path = "reply.ai.rs"]
mod reply;
#[path = "rig.ai.rs"]
mod rig;
#[path = "router.ai.rs"]
mod router;
#[path = "state_db.ai.rs"]
pub mod state_db;
#[path = "target.ai.rs"]
mod target;
#[path = "user_rhino.ai.rs"]
mod user_rhino;
#[path = "wait.ai.rs"]
pub mod wait;

pub use error::{Context, RigError, RigResult};
pub use home::{Home, rig_root};
pub use reply::{Echo, SlotView, ToolReply};
pub use rig::Rig;
pub use router::{Exit, Output, REPLY_TIMEOUT, RequestId, RouterProcess, SPAWN_TIMEOUT};
pub use target::{LaunchTargets, launch_targets};
pub use user_rhino::UserRhino;

pub const RIG_ROOT_ENV: &str = "RHINO_MCP_RIG_ROOT";
pub const FAKE_MODE_ENV: &str = "RHINO_FAKE_MODE";
pub const LAUNCH_MODE_FILE: &str = "fake-launch-mode";
pub const FAKE_START_ENV: &str = "RHINO_FAKE_START";
pub const FAKE_VERSION_ENV: &str = "RHINO_FAKE_VERSION";
pub const FAKE_EARLY_MS_ENV: &str = "RHINO_FAKE_EARLY_MS";
pub const FAKE_HEARTBEAT_MS_ENV: &str = "RHINO_FAKE_HEARTBEAT_MS";
pub const FAKE_TAG_ENV: &str = "RHINO_FAKE_TAG";
pub const HOME_ENV: &str = "RHINO_MCP_HOME";
pub const AUTOSTART_PORT_ENV: &str = "RHINO_MCP_AUTOSTART_PORT";
