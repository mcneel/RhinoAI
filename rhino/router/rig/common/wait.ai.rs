use std::thread;
use std::time::{Duration, Instant};

use super::error::{RigError, RigResult};

pub const POLL: Duration = Duration::from_millis(20);

pub fn until<T>(timeout: Duration, mut probe: impl FnMut() -> RigResult<Option<T>>) -> RigResult<Option<T>> {
    let deadline = Instant::now() + timeout;
    loop {
        if let Some(found) = probe()? {
            return Ok(Some(found));
        }
        if Instant::now() >= deadline {
            return Ok(None);
        }
        thread::sleep(POLL);
    }
}

pub fn require<T>(what: &str, timeout: Duration, probe: impl FnMut() -> RigResult<Option<T>>) -> RigResult<T> {
    until(timeout, probe)?.ok_or_else(|| RigError::new(format!("timed out after {timeout:?} waiting until {what}")))
}
