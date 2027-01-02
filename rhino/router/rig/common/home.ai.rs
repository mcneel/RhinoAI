use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

use super::error::{Context, RigResult};
use super::{LAUNCH_MODE_FILE, RIG_ROOT_ENV};
use super::{files, journal, process};

static SERIAL: AtomicU32 = AtomicU32::new(0);

pub fn rig_root() -> PathBuf {
    std::env::var_os(RIG_ROOT_ENV).filter(|root| !root.is_empty()).map_or_else(|| std::env::temp_dir().join("rhino-mcp-rig"), PathBuf::from)
}

#[derive(Debug)]
pub struct Home {
    root: PathBuf,
    keep: AtomicBool,
}

impl Home {
    pub fn fresh(label: &str) -> RigResult<Home> {
        let millis = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |since| since.as_millis());
        let serial = SERIAL.fetch_add(1, Ordering::Relaxed);
        let root = rig_root().join(format!("{label}-{}-{serial}-{millis}", std::process::id()));
        let home = Home { root, keep: AtomicBool::new(false) };
        for dir in [home.listeners(), home.journals(), home.crash_reports()] {
            fs::create_dir_all(&dir).context(format!("create {}", dir.display()))?;
        }
        Ok(home)
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    pub fn ai(&self) -> PathBuf {
        self.root.join("ai")
    }

    pub fn listeners(&self) -> PathBuf {
        self.ai().join("listeners")
    }

    pub fn state_db(&self) -> PathBuf {
        self.ai().join("state.db")
    }

    pub fn journals(&self) -> PathBuf {
        journal::dir(&self.root)
    }

    pub fn user_home(&self) -> PathBuf {
        self.root.join("user")
    }

    pub fn crash_reports(&self) -> PathBuf {
        self.user_home().join("Library").join("Logs").join("DiagnosticReports")
    }

    pub fn log(&self, name: &str) -> PathBuf {
        self.root.join(name)
    }

    pub fn set_launch_mode(&self, mode: &str) -> RigResult<()> {
        files::write_atomically(&self.root.join(LAUNCH_MODE_FILE), mode.as_bytes())
    }

    pub fn clear_launch_mode(&self) -> RigResult<()> {
        match fs::remove_file(self.root.join(LAUNCH_MODE_FILE)) {
            Err(error) if error.kind() != std::io::ErrorKind::NotFound => Err(error.into()),
            _ => Ok(()),
        }
    }

    pub fn stop_running_fakes(&self) -> Vec<u32> {
        let Ok(fakes) = journal::read_all(&self.journals()) else {
            return Vec::new();
        };
        fakes.iter().map(|fake| fake.pid).filter(|pid| process::alive(*pid) && process::is_fake(*pid) && process::kill(*pid).is_ok()).collect()
    }

    pub fn keep(&self) {
        self.keep.store(true, Ordering::Relaxed);
    }
}

impl Drop for Home {
    fn drop(&mut self) {
        let stopped = self.stop_running_fakes();
        if std::thread::panicking() || self.keep.load(Ordering::Relaxed) {
            let _ = writeln!(std::io::stderr(), "rig: kept {} (stopped leftover fakes {stopped:?})", self.root.display());
        } else {
            let _ = fs::remove_dir_all(&self.root);
        }
    }
}
