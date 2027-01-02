use std::path::Path;
use std::process::Command;
use std::time::Duration;

use super::error::{Context, RigError, RigResult};
use super::wait;

pub fn isolated_command(exe: &Path) -> Command {
    let mut command = Command::new(exe);
    for (key, _) in std::env::vars_os() {
        if key.to_str().is_some_and(|key| key.starts_with("RHINO_MCP_") || key.starts_with("RHINO_FAKE_")) {
            command.env_remove(&key);
        }
    }
    command
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Signal {
    Term,
    Int,
    Hup,
    Kill,
}

#[cfg(unix)]
fn unix_pid(pid: u32) -> Option<rustix::process::Pid> {
    i32::try_from(pid).ok().and_then(rustix::process::Pid::from_raw)
}

#[cfg(unix)]
pub fn alive(pid: u32) -> bool {
    let Some(target) = unix_pid(pid) else {
        return false;
    };
    match rustix::process::test_kill_process(target) {
        Ok(()) => !zombie(pid),
        Err(error) => error == rustix::io::Errno::PERM,
    }
}

#[cfg(target_os = "linux")]
fn zombie(pid: u32) -> bool {
    std::fs::read_to_string(format!("/proc/{pid}/stat"))
        .ok()
        .and_then(|stat| stat.rsplit_once(')').map(|(_, rest)| rest.trim_start().starts_with('Z')))
        .unwrap_or(false)
}

#[cfg(all(unix, not(target_os = "linux")))]
fn zombie(pid: u32) -> bool {
    command_output("ps", &["-o", "stat=", "-p", &pid.to_string()]).is_some_and(|stat| stat.starts_with('Z'))
}

#[cfg(unix)]
pub fn signal(pid: u32, signal: Signal) -> RigResult<()> {
    let target = unix_pid(pid).context(format!("{pid} is not a process id"))?;
    let signal = match signal {
        Signal::Term => rustix::process::Signal::TERM,
        Signal::Int => rustix::process::Signal::INT,
        Signal::Hup => rustix::process::Signal::HUP,
        Signal::Kill => rustix::process::Signal::KILL,
    };
    rustix::process::kill_process(target, signal).context(format!("signal pid {pid}"))
}

#[cfg(unix)]
pub fn kill(pid: u32) -> RigResult<()> {
    signal(pid, Signal::Kill)
}

#[cfg(windows)]
pub fn alive(pid: u32) -> bool {
    command_line(pid).is_some_and(|row| row.contains(&format!("\"{pid}\"")))
}

#[cfg(windows)]
pub fn kill(pid: u32) -> RigResult<()> {
    let output = Command::new("taskkill").args(["/PID", &pid.to_string(), "/T", "/F"]).output().context("run taskkill")?;
    if output.status.success() { Ok(()) } else { Err(RigError::new(format!("taskkill {pid}: {}", String::from_utf8_lossy(&output.stderr).trim()))) }
}

#[cfg(unix)]
pub fn command_line(pid: u32) -> Option<String> {
    command_output("ps", &["-o", "command=", "-p", &pid.to_string()])
}

#[cfg(windows)]
pub fn command_line(pid: u32) -> Option<String> {
    command_output("tasklist", &["/FI", &format!("PID eq {pid}"), "/FO", "CSV", "/NH"])
}

pub fn wait_dead(pid: u32, timeout: Duration) -> RigResult<()> {
    wait::require(&format!("pid {pid} exits"), timeout, || Ok((!alive(pid)).then_some(())))
}

pub fn dead_pids(count: usize) -> Vec<u32> {
    (2..=99_998_u32).rev().filter(|pid| !alive(*pid)).take(count).collect()
}

pub fn is_fake(pid: u32) -> bool {
    command_line(pid).is_some_and(|line| ["fake-rhino", "FakeRhino", "rhino-mcp-host"].iter().any(|name| line.contains(name)))
}

#[cfg(unix)]
pub fn resident_kib(pid: u32) -> Option<u64> {
    command_output("ps", &["-o", "rss=", "-p", &pid.to_string()]).and_then(|rss| rss.parse().ok())
}

#[cfg(windows)]
pub fn resident_kib(_pid: u32) -> Option<u64> {
    None
}

fn command_output(program: &str, args: &[&str]) -> Option<String> {
    let output = Command::new(program).args(args).output().ok()?;
    let text = String::from_utf8_lossy(&output.stdout).trim().to_owned();
    (output.status.success() && !text.is_empty()).then_some(text)
}
