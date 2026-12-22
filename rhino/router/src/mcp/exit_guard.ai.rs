use crate::cancel::{Shutdown, ShutdownCause};

pub struct ShutdownOnExit {
    shutdown: Shutdown,
    cause: ShutdownCause,
}

impl ShutdownOnExit {
    pub fn new(shutdown: Shutdown, cause: ShutdownCause) -> ShutdownOnExit {
        ShutdownOnExit { shutdown, cause }
    }
}

impl Drop for ShutdownOnExit {
    fn drop(&mut self) {
        self.shutdown.trigger(self.cause);
    }
}
