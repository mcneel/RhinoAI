#![allow(unsafe_code, reason = "signal mask and sigwait calls have no safe wrapper in the allowed dependencies")]

use std::ffi::c_int;
use std::io;
use std::thread;

use crate::cancel::{Shutdown, ShutdownCause, Signal};
use crate::domain::errors::PlatformError;

#[cfg(target_os = "macos")]
const SIG_BLOCK: c_int = 1;
#[cfg(target_os = "linux")]
const SIG_BLOCK: c_int = 0;

const SIGHUP: c_int = 1;
const SIGINT: c_int = 2;
const SIGQUIT: c_int = 3;
const SIGTERM: c_int = 15;

const SHUTDOWN_SIGNALS: [(c_int, Signal); 4] = [(SIGINT, Signal::Interrupt), (SIGTERM, Signal::Terminate), (SIGHUP, Signal::Hangup), (SIGQUIT, Signal::Quit)];

#[repr(C, align(8))]
struct SignalSet([u8; 128]);

unsafe extern "C" {
    fn sigemptyset(set: *mut SignalSet) -> c_int;
    fn sigaddset(set: *mut SignalSet, signal: c_int) -> c_int;
    fn pthread_sigmask(how: c_int, set: *const SignalSet, old: *mut SignalSet) -> c_int;
    fn sigwait(set: *const SignalSet, signal: *mut c_int) -> c_int;
}

impl SignalSet {
    fn shutdown() -> io::Result<SignalSet> {
        let mut set = SignalSet([0; 128]);
        // SAFETY: set is a writable, aligned buffer at least as large as sigset_t on macOS and Linux.
        if unsafe { sigemptyset(&raw mut set) } != 0 {
            return Err(io::Error::last_os_error());
        }
        for (number, _) in SHUTDOWN_SIGNALS {
            // SAFETY: set was initialised by sigemptyset and number is a valid signal.
            if unsafe { sigaddset(&raw mut set, number) } != 0 {
                return Err(io::Error::last_os_error());
            }
        }
        Ok(set)
    }

    fn block_in_this_thread(&self) -> io::Result<()> {
        // SAFETY: self is an initialised signal set and a null old set is allowed.
        match unsafe { pthread_sigmask(SIG_BLOCK, self, std::ptr::null_mut()) } {
            0 => Ok(()),
            code => Err(io::Error::from_raw_os_error(code)),
        }
    }

    fn wait(&self) -> io::Result<c_int> {
        let mut number: c_int = 0;
        // SAFETY: self is an initialised signal set and number is a writable c_int.
        match unsafe { sigwait(self, &raw mut number) } {
            0 => Ok(number),
            code => Err(io::Error::from_raw_os_error(code)),
        }
    }
}

pub(super) fn watch_shutdown_signals(shutdown: &Shutdown) -> Result<(), PlatformError> {
    let error = |op: &'static str| move |error: io::Error| PlatformError { op, detail: error.to_string() };
    let set = SignalSet::shutdown().map_err(error("build the shutdown signal set"))?;
    set.block_in_this_thread().map_err(error("block the shutdown signals"))?;
    let shutdown = shutdown.clone();
    thread::Builder::new().name("signals".to_owned()).spawn(move || forward_signals(&set, &shutdown)).map_err(error("start the signal thread"))?;
    Ok(())
}

fn forward_signals(set: &SignalSet, shutdown: &Shutdown) {
    loop {
        match set.wait() {
            Ok(number) => {
                if let Some((_, signal)) = SHUTDOWN_SIGNALS.into_iter().find(|(known, _)| *known == number) {
                    shutdown.trigger(ShutdownCause::Signal(signal));
                }
            }
            Err(error) => {
                log_error!("waiting for shutdown signals failed, signals now go unanswered: {error}");
                return;
            }
        }
    }
}
