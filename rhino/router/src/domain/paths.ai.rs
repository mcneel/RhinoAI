use std::ffi::OsStr;
use std::path::{Path, PathBuf};

pub const HOME_OVERRIDE_ENV: &str = "RHINO_MCP_HOME";
pub const AUTOSTART_PORT_ENV: &str = "RHINO_MCP_AUTOSTART_PORT";

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub struct HomePaths {
    base: PathBuf,
}

impl HomePaths {
    pub fn resolve(home_override: Option<&OsStr>, app_data: Option<&Path>) -> Option<HomePaths> {
        match home_override.filter(|value| !value.is_empty()) {
            Some(home) => Some(HomePaths::from_base(Path::new(home).join("ai"))),
            None => app_data.map(|dir| HomePaths::from_base(dir.join("McNeel").join("Rhinoceros").join("ai"))),
        }
    }

    pub fn from_base(base: PathBuf) -> HomePaths {
        HomePaths { base }
    }

    pub fn base(&self) -> &Path {
        &self.base
    }

    pub fn listeners(&self) -> PathBuf {
        self.base.join("listeners")
    }

    pub fn state_db(&self) -> PathBuf {
        self.base.join("state.db")
    }

    pub fn logs(&self) -> PathBuf {
        self.base.join("logs")
    }
}

#[cfg(test)]
mod tests {
    use std::ffi::OsStr;
    use std::path::Path;

    use super::HomePaths;

    #[test]
    fn the_override_wins_unless_it_is_empty() {
        let app_data = Some(Path::new("/data"));
        let overridden = HomePaths::resolve(Some(OsStr::new("/isolated")), app_data).unwrap();
        assert_eq!(overridden.state_db(), Path::new("/isolated/ai/state.db"));
        let shared = HomePaths::resolve(Some(OsStr::new("")), app_data).unwrap();
        assert_eq!(shared.listeners(), Path::new("/data/McNeel/Rhinoceros/ai/listeners"));
        assert_eq!(HomePaths::resolve(None, None), None);
    }
}
