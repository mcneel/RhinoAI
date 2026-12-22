use std::collections::BTreeMap;
use std::ffi::{OsStr, OsString};
use std::fmt;
use std::path::{Path, PathBuf};
use std::time::Duration;

use crate::domain::paths::{HOME_OVERRIDE_ENV, HomePaths};
use crate::domain::text::{ID_CHARS, excerpt};
use crate::domain::version::{RequestedVersion, RhinoOverrides, RhinoVersion};
use crate::logging::Level;

pub const DEFAULT_STARTUP_TIMEOUT: Duration = Duration::from_secs(120);
pub const DEFAULT_TOOL_TIMEOUT: Duration = Duration::from_secs(600);

const DEFAULT_VERSION_ENV: &str = "RHINO_MCP_DEFAULT_VERSION";
const STARTUP_TIMEOUT_ENV: &str = "RHINO_MCP_STARTUP_TIMEOUT";
const TOOL_TIMEOUT_ENV: &str = "RHINO_MCP_TOOL_TIMEOUT";
const RHINO_EXE_ENV_PREFIX: &str = "RHINO_MCP_RHINO_EXE_";
const LOG_ENV: &str = "RHINO_MCP_LOG";

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct Config {
    pub default_version: RequestedVersion,
    pub startup_timeout: Duration,
    pub tool_timeout: Duration,
    pub overrides: RhinoOverrides,
    pub home: HomePaths,
    pub log_level: Level,
}

#[derive(Clone, PartialEq, Eq, Debug)]
pub struct Parsed {
    pub config: Config,
    pub warnings: Vec<String>,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum ConfigError {
    NoHome,
}

impl fmt::Display for ConfigError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            ConfigError::NoHome => f.write_str("cannot find the application data folder; set RHINO_MCP_HOME"),
        }
    }
}

impl std::error::Error for ConfigError {}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Flag {
    DefaultVersion,
    StartupTimeout,
    ToolTimeout,
    RhinoExe,
}

impl Flag {
    fn parse(arg: &str) -> Option<Flag> {
        match arg {
            "--default-version" | "-v" => Some(Flag::DefaultVersion),
            "--startup-timeout" => Some(Flag::StartupTimeout),
            "--tool-timeout" => Some(Flag::ToolTimeout),
            "--rhino-exe" => Some(Flag::RhinoExe),
            _ => None,
        }
    }
}

impl Config {
    pub fn parse(args: &[OsString], env: &BTreeMap<OsString, OsString>, app_data: Option<&Path>) -> Result<Parsed, ConfigError> {
        let home = HomePaths::resolve(var(env, HOME_OVERRIDE_ENV), app_data).ok_or(ConfigError::NoHome)?;
        let config = Config {
            default_version: RequestedVersion::Known(RhinoVersion::Eight),
            startup_timeout: DEFAULT_STARTUP_TIMEOUT,
            tool_timeout: DEFAULT_TOOL_TIMEOUT,
            overrides: RhinoOverrides::default(),
            home,
            log_level: Level::Info,
        };
        let mut parser = Parser { config, warnings: Vec::new() };
        parser.read_env(env);
        parser.read_args(args);
        Ok(Parsed { config: parser.config, warnings: parser.warnings })
    }
}

struct Parser {
    config: Config,
    warnings: Vec<String>,
}

impl Parser {
    fn read_env(&mut self, env: &BTreeMap<OsString, OsString>) {
        let non_blank = |name: &str| var(env, name).filter(|value| !is_blank(value));
        if let Some(value) = non_blank(DEFAULT_VERSION_ENV) {
            self.default_version(DEFAULT_VERSION_ENV, value);
        }
        if let Some(value) = non_blank(STARTUP_TIMEOUT_ENV) {
            self.config.startup_timeout = self.timeout(STARTUP_TIMEOUT_ENV, value, self.config.startup_timeout);
        }
        if let Some(value) = non_blank(TOOL_TIMEOUT_ENV) {
            self.config.tool_timeout = self.timeout(TOOL_TIMEOUT_ENV, value, self.config.tool_timeout);
        }
        for version in RhinoVersion::ALL {
            if let Some(path) = non_blank(&format!("{RHINO_EXE_ENV_PREFIX}{version}")) {
                self.config.overrides.set(version, PathBuf::from(path));
            }
        }
        if let Some(value) = non_blank(LOG_ENV) {
            match value.to_str().and_then(Level::parse) {
                Some(level) => self.config.log_level = level,
                None => self.warn(format!("{LOG_ENV} is '{}', not error, warn, info or debug; logging at {}", shown(value), self.config.log_level)),
            }
        }
    }

    fn read_args(&mut self, args: &[OsString]) {
        let mut args = args.iter();
        while let Some(arg) = args.next() {
            let Some((flag, name)) = arg.to_str().and_then(|name| Flag::parse(name).map(|flag| (flag, name))) else {
                self.warn(format!("ignored unknown argument '{}'", shown(arg)));
                continue;
            };
            let Some(value) = args.next() else {
                self.warn(format!("ignored {name} at the end of the command line: it needs a value"));
                return;
            };
            match flag {
                Flag::DefaultVersion => self.default_version(name, value),
                Flag::StartupTimeout => self.config.startup_timeout = self.timeout(name, value, self.config.startup_timeout),
                Flag::ToolTimeout => self.config.tool_timeout = self.timeout(name, value, self.config.tool_timeout),
                Flag::RhinoExe => self.rhino_exe(name, value),
            }
        }
    }

    fn default_version(&mut self, source: &str, value: &OsStr) {
        let Some(text) = value.to_str().map(str::trim).filter(|text| !text.is_empty()) else {
            self.warn(format!("{source} '{}' is not a version; keeping {}", shown(value), self.config.default_version));
            return;
        };
        let version = RequestedVersion::parse(text);
        if version.known().is_none() {
            self.warn(format!("{source} '{version}' is not a known Rhino version (8, 9, WIP or BETA)"));
        }
        self.config.default_version = version;
    }

    fn timeout(&mut self, source: &str, value: &OsStr, current: Duration) -> Duration {
        match value.to_str().and_then(|text| text.trim().parse::<u32>().ok()).filter(|seconds| *seconds > 0) {
            Some(seconds) => Duration::from_secs(u64::from(seconds)),
            None => {
                self.warn(format!("{source} '{}' is not a whole number of seconds from 1 to {}; keeping {}s", shown(value), u32::MAX, current.as_secs()));
                current
            }
        }
    }

    fn rhino_exe(&mut self, source: &str, value: &OsStr) {
        let Some((key, path)) = value.to_str().and_then(|text| text.split_once('=')) else {
            self.warn(format!("{source} expects <version>=<path>, not '{}'", shown(value)));
            return;
        };
        match RhinoVersion::parse(key) {
            None => self.warn(format!("{source} names '{}', which is not 8, 9, WIP or BETA", excerpt(key, ID_CHARS))),
            Some(version) if path.trim().is_empty() => self.config.overrides.remove(version),
            Some(version) => self.config.overrides.set(version, PathBuf::from(path)),
        }
    }

    fn warn(&mut self, warning: String) {
        self.warnings.push(warning);
    }
}

fn var<'a>(env: &'a BTreeMap<OsString, OsString>, name: &str) -> Option<&'a OsStr> {
    let exact = env.get(OsStr::new(name)).map(OsString::as_os_str);
    if exact.is_some() || !cfg!(windows) {
        return exact;
    }
    env.iter().find(|(key, _)| key.to_str().is_some_and(|key| key.eq_ignore_ascii_case(name))).map(|(_, value)| value.as_os_str())
}

fn is_blank(value: &OsStr) -> bool {
    value.to_str().is_some_and(|text| text.trim().is_empty())
}

fn shown(value: &OsStr) -> String {
    excerpt(&value.to_string_lossy(), ID_CHARS).into_owned()
}
