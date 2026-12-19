use std::path::PathBuf;
use std::time::SystemTime;

use super::os;
use crate::domain::version::{RhinoOverrides, RhinoVersion};

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum TargetSource {
    Override,
    Installed,
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub struct LaunchTarget {
    pub version: RhinoVersion,
    pub path: PathBuf,
    pub source: TargetSource,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum Channel {
    Release,
    Wip,
    Beta,
}

impl Channel {
    #[cfg(not(target_os = "linux"))]
    pub(super) fn from_name(name: &str) -> Channel {
        let name = name.to_ascii_uppercase();
        if name.contains("WIP") {
            Channel::Wip
        } else if name.contains("BETA") {
            Channel::Beta
        } else {
            Channel::Release
        }
    }

    fn wanted_by(version: RhinoVersion) -> Channel {
        match version {
            RhinoVersion::Eight | RhinoVersion::Nine => Channel::Release,
            RhinoVersion::Wip => Channel::Wip,
            RhinoVersion::Beta => Channel::Beta,
        }
    }
}

#[derive(Clone, Debug)]
pub(super) struct Install {
    pub(super) major: u32,
    pub(super) channel: Channel,
    pub(super) path: PathBuf,
    pub(super) modified: Option<SystemTime>,
}

#[derive(Clone, Debug)]
pub struct Locator {
    overrides: RhinoOverrides,
}

impl Locator {
    pub fn new(overrides: RhinoOverrides) -> Locator {
        Locator { overrides }
    }

    pub fn resolve(&self, version: RhinoVersion) -> Option<LaunchTarget> {
        self.overridden(version).or_else(|| installed(&os::installs(), version))
    }

    pub fn resolvable(&self) -> Vec<RhinoVersion> {
        let installs = os::installs();
        RhinoVersion::ALL.into_iter().filter(|version| self.overridden(*version).or_else(|| installed(&installs, *version)).is_some()).collect()
    }

    fn overridden(&self, version: RhinoVersion) -> Option<LaunchTarget> {
        let path = self.overrides.candidates(version).into_iter().find_map(os::launchable)?;
        Some(LaunchTarget { version, path, source: TargetSource::Override })
    }
}

fn installed(installs: &[Install], version: RhinoVersion) -> Option<LaunchTarget> {
    let wanted = Channel::wanted_by(version);
    let best = installs
        .iter()
        .filter(|install| install.major == version.family().major())
        .max_by(|a, b| (a.channel == wanted, a.modified, &a.path).cmp(&(b.channel == wanted, b.modified, &b.path)))?;
    Some(LaunchTarget { version, path: best.path.clone(), source: TargetSource::Installed })
}
