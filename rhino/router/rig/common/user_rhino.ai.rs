use std::fs::File;
use std::path::Path;
use std::process::{Command, Stdio};
use std::time::Duration;

use super::HOME_ENV;
use super::error::{Context, RigError, RigResult};
use super::home::Home;
use super::journal;
use super::process;
use super::wait;

const STARTUP: Duration = Duration::from_secs(10);
const EXIT: Duration = Duration::from_secs(10);

#[derive(Debug)]
pub struct UserRhino {
    pid: u32,
    port: u16,
}

impl UserRhino {
    pub fn start(fake_exe: &Path, home: &Home, log_name: &str, env: &[(&str, &str)]) -> RigResult<UserRhino> {
        let log_path = home.log(log_name);
        let log = File::create(&log_path).context(format!("create {}", log_path.display()))?;
        let mut command = detached(fake_exe);
        command.env(HOME_ENV, home.root()).envs(env.iter().copied()).stdin(Stdio::null()).stderr(log);
        let pid = start_detached(command).context(format!("start {}", fake_exe.display()))?;
        let journals = home.journals();
        let listening = wait::until(STARTUP, || {
            if let Some(port) = journal::read(&journals, pid)?.and_then(|log| log.listening().first().copied()) {
                return Ok(Some(port));
            }
            if process::alive(pid) { Ok(None) } else { Err(RigError::new(format!("fake Rhino {pid} exited during startup, see {}", log_path.display()))) }
        });
        match listening {
            Ok(Some(port)) => Ok(UserRhino { pid, port }),
            Ok(None) => {
                let _ = stop(pid);
                Err(RigError::new(format!("fake Rhino {pid} did not listen within {STARTUP:?}, see {}", log_path.display())))
            }
            Err(error) => {
                let _ = stop(pid);
                Err(error)
            }
        }
    }

    pub fn pid(&self) -> u32 {
        self.pid
    }

    pub fn port(&self) -> u16 {
        self.port
    }

    pub fn running(&self) -> bool {
        process::alive(self.pid)
    }

    pub fn kill(&self) -> RigResult<()> {
        stop(self.pid)
    }
}

impl Drop for UserRhino {
    fn drop(&mut self) {
        let _ = stop(self.pid);
    }
}

fn stop(pid: u32) -> RigResult<()> {
    if process::alive(pid) && process::is_fake(pid) {
        process::kill(pid)?;
    }
    process::wait_dead(pid, EXIT)
}

#[cfg(unix)]
fn detached(fake_exe: &Path) -> Command {
    let mut command = process::isolated_command(Path::new("/bin/sh"));
    command.arg("-c").arg("\"$0\" </dev/null >/dev/null & echo $!").arg(fake_exe);
    command
}

#[cfg(unix)]
fn start_detached(mut command: Command) -> RigResult<u32> {
    let output = command.stdout(Stdio::piped()).output()?;
    let text = String::from_utf8_lossy(&output.stdout);
    text.trim().parse().context(format!("no pid from the detaching shell: '{}'", text.trim()))
}

#[cfg(windows)]
fn detached(fake_exe: &Path) -> Command {
    let mut command = process::isolated_command(fake_exe);
    command.stdout(Stdio::null());
    command
}

#[cfg(windows)]
fn start_detached(mut command: Command) -> RigResult<u32> {
    Ok(command.spawn()?.id())
}
