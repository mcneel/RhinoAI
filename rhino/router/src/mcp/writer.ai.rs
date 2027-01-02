use std::io::{self, Write};
use std::sync::mpsc::{self, Receiver, SyncSender};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, PoisonError};
use std::thread;
use std::time::{Duration, Instant};

use crate::cancel::{Shutdown, ShutdownCause, deadline_after};
use crate::mcp::exit_guard::ShutdownOnExit;
use crate::mcp::jsonrpc::Line;

const QUEUED_LINES: usize = 64;

#[derive(Clone, Debug)]
pub struct Writer {
    lines: SyncSender<Line>,
    progress: Arc<Progress>,
}

#[derive(Debug, Default)]
struct Progress {
    counts: Mutex<Counts>,
    changed: Condvar,
}

#[derive(Debug, Default)]
struct Counts {
    sent: u64,
    written: u64,
    stopped: bool,
}

impl Writer {
    pub fn spawn(shutdown: Shutdown) -> io::Result<Writer> {
        let (lines, queue) = mpsc::sync_channel(QUEUED_LINES);
        let progress = Arc::new(Progress::default());
        let tracker = Arc::clone(&progress);
        let ends_session = ShutdownOnExit::new(shutdown, ShutdownCause::OutputClosed);
        thread::Builder::new().name("stdout".to_owned()).spawn(move || {
            let _ends_session = ends_session;
            write_lines(&queue, &mut io::stdout().lock(), &tracker);
        })?;
        Ok(Writer { lines, progress })
    }

    pub fn send(&self, line: Line) {
        self.progress.update(|counts| counts.sent += 1);
        if self.lines.send(line).is_err() {
            log_debug!("stdout is closed, so a reply was dropped");
        }
    }

    pub fn drain(&self, budget: Duration) {
        let deadline = deadline_after(budget);
        let mut counts = self.progress.counts();
        let target = counts.sent;
        while counts.written < target && !counts.stopped {
            let remaining = deadline.saturating_duration_since(Instant::now());
            if remaining.is_zero() {
                log_warn!("{} replies were still waiting for stdout at exit", target.saturating_sub(counts.written));
                return;
            }
            counts = self.progress.changed.wait_timeout(counts, remaining).unwrap_or_else(PoisonError::into_inner).0;
        }
    }
}

impl Progress {
    fn counts(&self) -> MutexGuard<'_, Counts> {
        self.counts.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn update(&self, change: impl FnOnce(&mut Counts)) {
        change(&mut self.counts());
        self.changed.notify_all();
    }
}

fn write_lines(queue: &Receiver<Line>, out: &mut impl Write, progress: &Progress) {
    for line in queue {
        let written = out.write_all(line.as_str().as_bytes()).and_then(|()| out.write_all(b"\n")).and_then(|()| out.flush());
        progress.update(|counts| counts.written += 1);
        if let Err(error) = written {
            log_error!("cannot write to stdout, shutting down: {error}");
            break;
        }
    }
    progress.update(|counts| counts.stopped = true);
}
