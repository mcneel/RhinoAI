use std::collections::VecDeque;
use std::fmt;
use std::panic::{self, AssertUnwindSafe};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, PoisonError};
use std::thread;

pub type Job = Box<dyn FnOnce() + Send + 'static>;

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
pub struct PoolFull;

impl fmt::Display for PoolFull {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("every tool-call worker is busy and the queue is full")
    }
}

pub struct CallPool {
    shared: Arc<Shared>,
}

struct Shared {
    state: Mutex<State>,
    job_ready: Condvar,
    max_workers: usize,
    max_queued: usize,
}

#[derive(Default)]
struct State {
    queue: VecDeque<Job>,
    workers: usize,
    idle: usize,
}

impl CallPool {
    pub fn new(max_workers: usize, max_queued: usize) -> CallPool {
        let state = Mutex::new(State::default());
        CallPool { shared: Arc::new(Shared { state, job_ready: Condvar::new(), max_workers, max_queued }) }
    }

    pub fn submit(&self, job: Job) -> Result<(), PoolFull> {
        let mut state = self.shared.lock();
        let waiting = state.queue.len();
        if state.idle <= waiting {
            if state.workers < self.shared.max_workers && self.start_worker(state.workers) {
                state.workers += 1;
            } else if state.workers == 0 || waiting >= self.shared.max_queued {
                return Err(PoolFull);
            }
        }
        state.queue.push_back(job);
        drop(state);
        self.shared.job_ready.notify_one();
        Ok(())
    }

    fn start_worker(&self, number: usize) -> bool {
        let shared = Arc::clone(&self.shared);
        match thread::Builder::new().name(format!("call-{number}")).spawn(move || shared.run_jobs()) {
            Ok(_) => true,
            Err(error) => {
                log_warn!("cannot start another tool-call worker: {error}");
                false
            }
        }
    }
}

impl Shared {
    fn lock(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn run_jobs(&self) {
        loop {
            let job = self.next_job();
            let _ = panic::catch_unwind(AssertUnwindSafe(job));
        }
    }

    fn next_job(&self) -> Job {
        let mut state = self.lock();
        loop {
            if let Some(job) = state.queue.pop_front() {
                return job;
            }
            state.idle += 1;
            state = self.job_ready.wait(state).unwrap_or_else(PoisonError::into_inner);
            state.idle -= 1;
        }
    }
}
