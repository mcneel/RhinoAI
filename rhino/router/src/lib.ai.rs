#[macro_use]
#[path = "logging.ai.rs"]
pub mod logging;

#[path = "cancel.ai.rs"]
pub mod cancel;

#[path = "domain/mod.ai.rs"]
pub mod domain;

#[path = "config.ai.rs"]
pub mod config;

#[path = "infra/mod.ai.rs"]
pub mod infra;

#[path = "app/mod.ai.rs"]
pub mod app;

#[path = "mcp/mod.ai.rs"]
pub mod mcp;

pub const SERVER_NAME: &str = "rhino-mcp-router";

pub const VERSION: &str = match option_env!("RHINO_MCP_ROUTER_VERSION") {
    Some(version) if !version.is_empty() => version,
    _ => env!("CARGO_PKG_VERSION"),
};
