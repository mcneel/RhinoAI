#[path = "../common/mod.ai.rs"]
mod common;

#[path = "config.ai.rs"]
mod config;
#[path = "http.ai.rs"]
mod http;
#[path = "listener.ai.rs"]
mod listener;
#[path = "mode.ai.rs"]
mod mode;
#[path = "plugin.ai.rs"]
mod plugin;
#[path = "rhino.ai.rs"]
mod rhino;

use std::io::Write;
use std::process::ExitCode;

fn main() -> ExitCode {
    let outcome = config::Config::from_env().and_then(rhino::run);
    match outcome {
        Ok(never) => match never {},
        Err(error) => {
            let _ = writeln!(std::io::stderr(), "fake-rhino: {error}");
            ExitCode::from(2)
        }
    }
}
