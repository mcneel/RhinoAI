use std::fmt;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, PoisonError};
use std::time::{Duration, Instant};

const FAR_FUTURE: Duration = Duration::from_secs(60 * 60 * 24 * 365);

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub struct Cancelled;

impl fmt::Display for Cancelled {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("cancelled")
    }
}

impl std::error::Error for Cancelled {}

pub fn deadline_after(duration: Duration) -> Instant {
    let now = Instant::now();
    now.checked_add(duration).or_else(|| now.checked_add(FAR_FUTURE)).unwrap_or(now)
}

#[derive(Clone)]
pub struct CancelToken {
    node: Arc<Node>,
}

struct Node {
    cancelled: AtomicBool,
    parent: Option<Arc<Node>>,
    bell: Arc<Bell>,
}

#[derive(Default)]
struct Bell {
    lock: Mutex<()>,
    ring: Condvar,
}

impl Bell {
    fn guard(&self) -> MutexGuard<'_, ()> {
        self.lock.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

impl CancelToken {
    pub fn new() -> CancelToken {
        CancelToken { node: Arc::new(Node { cancelled: AtomicBool::new(false), parent: None, bell: Arc::default() }) }
    }

    pub fn child(&self) -> CancelToken {
        let node = Node { cancelled: AtomicBool::new(false), parent: Some(Arc::clone(&self.node)), bell: Arc::clone(&self.node.bell) };
        CancelToken { node: Arc::new(node) }
    }

    pub fn cancel(&self) {
        self.node.cancelled.store(true, Ordering::Release);
        let _guard = self.node.bell.guard();
        self.node.bell.ring.notify_all();
    }

    pub fn is_cancelled(&self) -> bool {
        let mut node = Some(&self.node);
        while let Some(current) = node {
            if current.cancelled.load(Ordering::Acquire) {
                return true;
            }
            node = current.parent.as_ref();
        }
        false
    }

    pub fn check(&self) -> Result<(), Cancelled> {
        if self.is_cancelled() { Err(Cancelled) } else { Ok(()) }
    }

    pub fn sleep(&self, duration: Duration) -> Result<(), Cancelled> {
        self.sleep_until(deadline_after(duration))
    }

    pub fn sleep_until(&self, deadline: Instant) -> Result<(), Cancelled> {
        let bell = &self.node.bell;
        let mut guard = bell.guard();
        loop {
            self.check()?;
            let remaining = deadline.saturating_duration_since(Instant::now());
            if remaining.is_zero() {
                return Ok(());
            }
            guard = bell.ring.wait_timeout(guard, remaining).unwrap_or_else(PoisonError::into_inner).0;
        }
    }
}

impl Default for CancelToken {
    fn default() -> Self {
        CancelToken::new()
    }
}

impl fmt::Debug for CancelToken {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CancelToken").field("cancelled", &self.is_cancelled()).finish()
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Signal {
    Interrupt,
    Terminate,
    Hangup,
    Quit,
    ConsoleClose,
    Logoff,
    SystemShutdown,
}

impl fmt::Display for Signal {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            Signal::Interrupt => "SIGINT",
            Signal::Terminate => "SIGTERM",
            Signal::Hangup => "SIGHUP",
            Signal::Quit => "SIGQUIT",
            Signal::ConsoleClose => "console close",
            Signal::Logoff => "logoff",
            Signal::SystemShutdown => "system shutdown",
        })
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum ShutdownCause {
    InputClosed,
    OutputClosed,
    Signal(Signal),
}

impl fmt::Display for ShutdownCause {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            ShutdownCause::InputClosed => f.write_str("stdin closed"),
            ShutdownCause::OutputClosed => f.write_str("stdout closed"),
            ShutdownCause::Signal(signal) => write!(f, "{signal}"),
        }
    }
}

#[derive(Clone)]
pub struct Shutdown {
    inner: Arc<ShutdownInner>,
}

struct ShutdownInner {
    token: CancelToken,
    state: Mutex<ShutdownState>,
    changed: Condvar,
}

#[derive(Default)]
struct ShutdownState {
    cause: Option<ShutdownCause>,
    finished: bool,
}

impl Shutdown {
    pub fn new() -> Shutdown {
        let inner = ShutdownInner { token: CancelToken::new(), state: Mutex::default(), changed: Condvar::new() };
        Shutdown { inner: Arc::new(inner) }
    }

    pub fn token(&self) -> CancelToken {
        self.inner.token.clone()
    }

    pub fn trigger(&self, cause: ShutdownCause) -> bool {
        let first = {
            let mut state = self.state();
            let first = state.cause.is_none();
            if first {
                state.cause = Some(cause);
            }
            first
        };
        if first {
            self.inner.token.cancel();
            self.inner.changed.notify_all();
        }
        first
    }

    pub fn cause(&self) -> Option<ShutdownCause> {
        self.state().cause
    }

    pub fn wait(&self) -> ShutdownCause {
        let mut state = self.state();
        loop {
            if let Some(cause) = state.cause {
                return cause;
            }
            state = self.inner.changed.wait(state).unwrap_or_else(PoisonError::into_inner);
        }
    }

    pub fn finish(&self) {
        self.state().finished = true;
        self.inner.changed.notify_all();
    }

    pub fn wait_finished(&self, timeout: Duration) -> bool {
        let deadline = deadline_after(timeout);
        let mut state = self.state();
        loop {
            if state.finished {
                return true;
            }
            let remaining = deadline.saturating_duration_since(Instant::now());
            if remaining.is_zero() {
                return false;
            }
            state = self.inner.changed.wait_timeout(state, remaining).unwrap_or_else(PoisonError::into_inner).0;
        }
    }

    fn state(&self) -> MutexGuard<'_, ShutdownState> {
        self.inner.state.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

impl Default for Shutdown {
    fn default() -> Self {
        Shutdown::new()
    }
}

impl fmt::Debug for Shutdown {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Shutdown").field("cause", &self.cause()).finish()
    }
}

#[cfg(test)]
mod tests {
    use std::thread;
    use std::time::{Duration, Instant};

    use super::{CancelToken, Shutdown, ShutdownCause, Signal};

    #[test]
    fn cancelling_a_parent_wakes_a_sleeping_child() {
        let root = CancelToken::new();
        let child = root.child().child();
        let sleeper = thread::spawn(move || child.sleep(Duration::from_secs(30)));
        thread::sleep(Duration::from_millis(20));
        let started = Instant::now();
        root.cancel();
        assert!(sleeper.join().unwrap().is_err());
        assert!(started.elapsed() < Duration::from_secs(5));
    }

    #[test]
    fn cancelling_a_child_leaves_the_parent_running() {
        let root = CancelToken::new();
        let child = root.child();
        child.cancel();
        assert!(child.is_cancelled());
        assert!(!root.is_cancelled());
        assert!(root.sleep(Duration::from_millis(1)).is_ok());
    }

    #[test]
    fn shutdown_keeps_the_first_cause_and_cancels_its_token() {
        let shutdown = Shutdown::new();
        let token = shutdown.token().child();
        assert!(shutdown.trigger(ShutdownCause::Signal(Signal::Hangup)));
        assert!(!shutdown.trigger(ShutdownCause::InputClosed));
        assert_eq!(shutdown.wait(), ShutdownCause::Signal(Signal::Hangup));
        assert!(token.is_cancelled());
        assert!(!shutdown.wait_finished(Duration::from_millis(1)));
        shutdown.finish();
        assert!(shutdown.wait_finished(Duration::from_millis(1)));
    }
}
