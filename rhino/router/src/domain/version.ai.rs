use std::fmt;
use std::path::{Path, PathBuf};

use super::text::{ID_CHARS, excerpt};

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum RhinoVersion {
    Eight,
    Nine,
    Wip,
    Beta,
}

impl RhinoVersion {
    pub const ALL: [RhinoVersion; 4] = [RhinoVersion::Eight, RhinoVersion::Nine, RhinoVersion::Wip, RhinoVersion::Beta];

    pub fn parse(token: &str) -> Option<RhinoVersion> {
        let token = token.trim();
        RhinoVersion::ALL.into_iter().find(|version| version.as_str().eq_ignore_ascii_case(token))
    }

    pub fn as_str(self) -> &'static str {
        match self {
            RhinoVersion::Eight => "8",
            RhinoVersion::Nine => "9",
            RhinoVersion::Wip => "WIP",
            RhinoVersion::Beta => "BETA",
        }
    }

    pub fn family(self) -> Family {
        match self {
            RhinoVersion::Eight => Family::Eight,
            RhinoVersion::Nine | RhinoVersion::Wip | RhinoVersion::Beta => Family::Nine,
        }
    }

    pub fn is_compatible(self, other: RhinoVersion) -> bool {
        self.family() == other.family()
    }
}

impl fmt::Display for RhinoVersion {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub enum Family {
    Eight,
    Nine,
}

impl Family {
    pub fn major(self) -> u32 {
        match self {
            Family::Eight => 8,
            Family::Nine => 9,
        }
    }
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub enum SlotVersion {
    Known(RhinoVersion),
    Other(String),
}

impl SlotVersion {
    pub const MAX_LEN: usize = 32;

    pub fn parse(raw: &str) -> Option<SlotVersion> {
        let raw = raw.trim();
        if let Some(version) = RhinoVersion::parse(raw) {
            return Some(SlotVersion::Known(version));
        }
        let usable = !raw.is_empty() && raw.len() <= SlotVersion::MAX_LEN && !raw.chars().any(char::is_control);
        usable.then(|| SlotVersion::Other(raw.to_owned()))
    }

    pub fn as_str(&self) -> &str {
        match self {
            SlotVersion::Known(version) => version.as_str(),
            SlotVersion::Other(raw) => raw,
        }
    }

    pub fn known(&self) -> Option<RhinoVersion> {
        match self {
            SlotVersion::Known(version) => Some(*version),
            SlotVersion::Other(_) => None,
        }
    }

    pub fn satisfies(&self, pin: RhinoVersion) -> bool {
        self.known().is_some_and(|version| version.is_compatible(pin))
    }
}

impl From<RhinoVersion> for SlotVersion {
    fn from(version: RhinoVersion) -> Self {
        SlotVersion::Known(version)
    }
}

impl fmt::Display for SlotVersion {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub enum RequestedVersion {
    Known(RhinoVersion),
    Unknown(String),
}

impl RequestedVersion {
    pub fn parse(raw: &str) -> RequestedVersion {
        RhinoVersion::parse(raw).map_or_else(|| RequestedVersion::Unknown(raw.to_owned()), RequestedVersion::Known)
    }

    pub fn known(&self) -> Option<RhinoVersion> {
        match self {
            RequestedVersion::Known(version) => Some(*version),
            RequestedVersion::Unknown(_) => None,
        }
    }

    pub fn as_str(&self) -> &str {
        match self {
            RequestedVersion::Known(version) => version.as_str(),
            RequestedVersion::Unknown(raw) => raw,
        }
    }

    pub fn choose_default(&self, resolvable: &[RhinoVersion]) -> RequestedVersion {
        if self.known().is_some_and(|version| resolvable.contains(&version)) {
            return self.clone();
        }
        RhinoVersion::ALL.into_iter().find(|version| resolvable.contains(version)).map_or_else(|| self.clone(), RequestedVersion::Known)
    }
}

impl From<RhinoVersion> for RequestedVersion {
    fn from(version: RhinoVersion) -> Self {
        RequestedVersion::Known(version)
    }
}

impl fmt::Display for RequestedVersion {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&excerpt(self.as_str(), ID_CHARS))
    }
}

#[derive(Clone, PartialEq, Eq, Default, Debug)]
pub struct RhinoOverrides {
    entries: Vec<(RhinoVersion, PathBuf)>,
}

impl RhinoOverrides {
    pub fn set(&mut self, version: RhinoVersion, path: PathBuf) {
        match self.entries.iter_mut().find(|(existing, _)| *existing == version) {
            Some(entry) => entry.1 = path,
            None => self.entries.push((version, path)),
        }
    }

    pub fn remove(&mut self, version: RhinoVersion) {
        self.entries.retain(|(existing, _)| *existing != version);
    }

    pub fn candidates(&self, requested: RhinoVersion) -> Vec<&Path> {
        let exact = self.entries.iter().filter(|(version, _)| *version == requested);
        let compatible = self.entries.iter().filter(|(version, _)| *version != requested && version.is_compatible(requested));
        exact.chain(compatible).map(|(_, path)| path.as_path()).collect()
    }
}

#[cfg(test)]
mod tests {
    use std::path::{Path, PathBuf};

    use super::{RequestedVersion, RhinoOverrides, RhinoVersion, SlotVersion};

    #[test]
    fn tokens_parse_case_insensitively_and_nine_beta_wip_share_a_family() {
        assert_eq!(RhinoVersion::parse(" wip "), Some(RhinoVersion::Wip));
        assert_eq!(RhinoVersion::parse("Beta"), Some(RhinoVersion::Beta));
        assert_eq!(RhinoVersion::parse("10"), None);
        assert!(RhinoVersion::Nine.is_compatible(RhinoVersion::Wip));
        assert!(!RhinoVersion::Eight.is_compatible(RhinoVersion::Beta));
    }

    #[test]
    fn slot_versions_keep_unknown_majors_but_only_known_ones_satisfy_a_pin() {
        assert_eq!(SlotVersion::parse("wip"), Some(SlotVersion::Known(RhinoVersion::Wip)));
        assert_eq!(SlotVersion::parse("10"), Some(SlotVersion::Other("10".to_owned())));
        assert_eq!(SlotVersion::parse("  "), None);
        assert!(SlotVersion::parse("9").is_some_and(|version| version.satisfies(RhinoVersion::Wip)));
        assert!(!SlotVersion::Other("10".to_owned()).satisfies(RhinoVersion::Wip));
    }

    #[test]
    fn default_version_prefers_the_configured_one_then_the_install_order() {
        let installed = [RhinoVersion::Nine, RhinoVersion::Wip];
        assert_eq!(RequestedVersion::Known(RhinoVersion::Wip).choose_default(&installed), RequestedVersion::Known(RhinoVersion::Wip));
        assert_eq!(RequestedVersion::Known(RhinoVersion::Eight).choose_default(&installed), RequestedVersion::Known(RhinoVersion::Nine));
        assert_eq!(RequestedVersion::parse("garbage").choose_default(&installed), RequestedVersion::Known(RhinoVersion::Nine));
        assert_eq!(RequestedVersion::parse("garbage").choose_default(&[]), RequestedVersion::Unknown("garbage".to_owned()));
    }

    #[test]
    fn override_candidates_put_the_exact_key_first() {
        let mut overrides = RhinoOverrides::default();
        overrides.set(RhinoVersion::Nine, PathBuf::from("/nine"));
        overrides.set(RhinoVersion::Eight, PathBuf::from("/eight"));
        overrides.set(RhinoVersion::Wip, PathBuf::from("/wip"));
        overrides.set(RhinoVersion::Nine, PathBuf::from("/nine-again"));
        assert_eq!(overrides.candidates(RhinoVersion::Wip), vec![Path::new("/wip"), Path::new("/nine-again")]);
        assert_eq!(overrides.candidates(RhinoVersion::Eight), vec![Path::new("/eight")]);
        overrides.remove(RhinoVersion::Wip);
        assert_eq!(overrides.candidates(RhinoVersion::Beta), vec![Path::new("/nine-again")]);
    }
}
