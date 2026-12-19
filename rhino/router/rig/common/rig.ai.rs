use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU32, Ordering};

use super::error::{RigError, RigResult};
use super::home::Home;
use super::journal::{self, FakeLog};
use super::router::{Output, RouterProcess};
use super::target::{LaunchTargets, launch_targets};
use super::user_rhino::UserRhino;
use super::{AUTOSTART_PORT_ENV, FAKE_MODE_ENV, FAKE_VERSION_ENV};

#[derive(Debug)]
pub struct Rig {
    home: Home,
    router_exe: PathBuf,
    fake_exe: PathBuf,
    targets: LaunchTargets,
    serial: AtomicU32,
}

impl Rig {
    pub fn new(label: &str, router_exe: &Path, fake_exe: &Path) -> RigResult<Rig> {
        for (what, path) in [("router", router_exe), ("fake Rhino", fake_exe)] {
            if !path.is_file() {
                return Err(RigError::new(format!("the {what} binary {} does not exist", path.display())));
            }
        }
        let targets = launch_targets(fake_exe)?;
        Ok(Rig { home: Home::fresh(label)?, router_exe: router_exe.to_path_buf(), fake_exe: fake_exe.to_path_buf(), targets, serial: AtomicU32::new(0) })
    }

    pub fn home(&self) -> &Home {
        &self.home
    }

    pub fn router_exe(&self) -> &Path {
        &self.router_exe
    }

    fn next(&self) -> u32 {
        self.serial.fetch_add(1, Ordering::Relaxed)
    }

    pub fn router(&self, args: &[&str], env: &[(&str, &str)]) -> RigResult<RouterProcess> {
        let tag = format!("router{}", self.next());
        RouterProcess::start(&self.router_exe, &self.home, &self.targets, &tag, args, env, Output::Read)
    }

    pub fn router_with_closed_stdout(&self, args: &[&str], env: &[(&str, &str)]) -> RigResult<RouterProcess> {
        let tag = format!("router{}", self.next());
        RouterProcess::start(&self.router_exe, &self.home, &self.targets, &tag, args, env, Output::Closed)
    }

    pub fn user_rhino(&self, version: &str) -> RigResult<UserRhino> {
        self.user_rhino_with(&[(FAKE_VERSION_ENV, version)])
    }

    pub fn user_rhino_with(&self, env: &[(&str, &str)]) -> RigResult<UserRhino> {
        UserRhino::start(&self.fake_exe, &self.home, &format!("user-rhino{}.stderr", self.next()), env)
    }

    pub fn foreign_listener(&self, port: u16) -> RigResult<UserRhino> {
        let port = port.to_string();
        UserRhino::start(&self.fake_exe, &self.home, &format!("foreign{}.stderr", self.next()), &[(FAKE_MODE_ENV, "foreign"), (AUTOSTART_PORT_ENV, &port)])
    }

    pub fn fakes(&self) -> RigResult<Vec<FakeLog>> {
        journal::read_all(&self.home.journals())
    }

    pub fn fakes_of(&self, router: &RouterProcess) -> RigResult<Vec<FakeLog>> {
        self.fakes_tagged(router.tag())
    }

    pub fn fakes_tagged(&self, tag: &str) -> RigResult<Vec<FakeLog>> {
        Ok(self.fakes()?.into_iter().filter(|fake| fake.tag() == Some(tag)).collect())
    }
}
