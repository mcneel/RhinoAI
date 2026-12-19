use std::env::VarError;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::Duration;

use crate::common::journal::Start;
use crate::common::{
    AUTOSTART_PORT_ENV, FAKE_EARLY_MS_ENV, FAKE_HEARTBEAT_MS_ENV, FAKE_MODE_ENV, FAKE_START_ENV, FAKE_TAG_ENV, FAKE_VERSION_ENV, HOME_ENV, LAUNCH_MODE_FILE,
    RigError, RigResult,
};
use crate::mode::Behavior;

#[derive(Clone, Debug)]
pub struct Config {
    pub home: PathBuf,
    pub start: Start,
    pub autostart: Option<u16>,
    pub behavior: Behavior,
    pub mode: String,
    pub version: String,
    pub early: Duration,
    pub heartbeat: Duration,
    pub tag: Option<String>,
}

impl Config {
    pub fn from_env() -> RigResult<Config> {
        let home = std::env::var_os(HOME_ENV)
            .filter(|home| !home.is_empty())
            .map(PathBuf::from)
            .ok_or_else(|| RigError::new(format!("{HOME_ENV} is not set; a fake Rhino never writes into the real home")))?;
        let autostart = optional(AUTOSTART_PORT_ENV)?
            .map(|port| port.parse::<u16>().ok().filter(|port| *port > 0).ok_or_else(|| RigError::new(format!("{AUTOSTART_PORT_ENV}={port} is not a port"))))
            .transpose()?;
        let args: Vec<String> = std::env::args().collect();
        let start = start_of(&args, optional(FAKE_START_ENV)?.as_deref());
        let launch_mode = match start {
            Start::User => None,
            Start::RunScript | Start::Host => fs::read_to_string(home.join(LAUNCH_MODE_FILE)).ok().map(|mode| mode.trim().to_owned()),
        };
        let mode = match launch_mode {
            Some(mode) => mode,
            None => optional(FAKE_MODE_ENV)?.unwrap_or_default(),
        };
        let behavior = Behavior::parse(&mode)?;
        if (start != Start::User || behavior.foreign) && autostart.is_none() {
            return Err(RigError::new(format!("this start needs {AUTOSTART_PORT_ENV}")));
        }
        Ok(Config {
            home,
            start,
            autostart,
            behavior,
            mode,
            version: optional(FAKE_VERSION_ENV)?.or_else(version_from_install_dir).unwrap_or_else(|| "9".to_owned()),
            early: millis(FAKE_EARLY_MS_ENV, 500)?,
            heartbeat: millis(FAKE_HEARTBEAT_MS_ENV, 15_000)?,
            tag: optional(FAKE_TAG_ENV)?.filter(|tag| !tag.is_empty()),
        })
    }
}

fn optional(name: &str) -> RigResult<Option<String>> {
    match std::env::var(name) {
        Ok(value) => Ok(Some(value)),
        Err(VarError::NotPresent) => Ok(None),
        Err(VarError::NotUnicode(_)) => Err(RigError::new(format!("{name} is not UTF-8"))),
    }
}

fn millis(name: &str, default: u64) -> RigResult<Duration> {
    let millis =
        optional(name)?.map(|text| text.parse::<u64>().map_err(|_| RigError::new(format!("{name}={text} is not a number of milliseconds")))).transpose()?;
    Ok(Duration::from_millis(millis.unwrap_or(default)))
}

fn version_from_install_dir() -> Option<String> {
    let exe = std::env::current_exe().ok()?;
    exe.components().find_map(|part| part.as_os_str().to_str()?.strip_prefix("Rhino ").map(str::to_owned))
}

fn start_of(args: &[String], start: Option<&str>) -> Start {
    let host = start == Some("host") || args.first().and_then(|exe| Path::new(exe).file_name()).is_some_and(|name| name == "rhino-mcp-host");
    let run_script = args.iter().skip(1).any(|arg| arg.to_ascii_lowercase().contains("runscript") && arg.contains("_MCPSpawn"));
    if host {
        Start::Host
    } else if run_script {
        Start::RunScript
    } else {
        Start::User
    }
}
