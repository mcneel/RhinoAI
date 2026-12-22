#[path = "names.ai.rs"]
pub mod names;
#[path = "routers.ai.rs"]
pub mod routers;
#[path = "rows.ai.rs"]
pub mod rows;
#[path = "schema.ai.rs"]
pub mod schema;
#[path = "writes.ai.rs"]
pub mod writes;

use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Mutex, MutexGuard, PoisonError};
use std::time::{Duration, Instant};
use std::{mem, thread};

use rusqlite::{Connection, ErrorCode, Transaction, TransactionBehavior};

use crate::domain::errors::StoreError;

pub const BUSY_TIMEOUT: Duration = Duration::from_secs(5);
const HURRIED_TIMEOUT: Duration = Duration::from_millis(250);
// SQLite's own lock wait runs under the state mutex, so it gets one slice; pause waits between slices, where hurry can cut a wait short.
const BUSY_SLICE: Duration = Duration::from_millis(100);
const BUSY_PAUSE: Duration = Duration::from_millis(20);

#[derive(Debug)]
pub struct Store {
    path: PathBuf,
    state: Mutex<State>,
    hurried: AtomicBool,
}

#[derive(Debug)]
enum State {
    Unopened,
    Open(Connection),
    Closed,
}

impl Store {
    pub fn open(path: PathBuf) -> Store {
        Store { path, state: Mutex::new(State::Unopened), hurried: AtomicBool::new(false) }
    }

    pub fn immediate<T>(&self, work: impl FnOnce(&Transaction<'_>) -> Result<T, StoreError>) -> Result<T, StoreError> {
        let began = Instant::now();
        loop {
            let busy = {
                let mut state = self.lock();
                match self.connection(&mut state).and_then(|connection| Transaction::new(connection, TransactionBehavior::Immediate).map_err(StoreError::from))
                {
                    Ok(transaction) => {
                        let value = work(&transaction)?;
                        transaction.commit()?;
                        return Ok(value);
                    }
                    Err(busy @ StoreError::Busy { .. }) => busy,
                    Err(error) => return Err(error),
                }
            };
            self.pause(began, busy)?;
        }
    }

    // A reader's upgrade to writer fails at once with SQLITE_BUSY (no busy handler runs for it), so a busy attempt reruns as IMMEDIATE.
    pub fn deferred<T>(&self, mut work: impl FnMut(&Transaction<'_>) -> Result<T, StoreError>) -> Result<T, StoreError> {
        let attempt = {
            let mut state = self.lock();
            self.connection(&mut state).and_then(|connection| {
                let transaction = Transaction::new(connection, TransactionBehavior::Deferred)?;
                let value = work(&transaction)?;
                transaction.commit()?;
                Ok(value)
            })
        };
        match attempt {
            Err(StoreError::Busy { .. }) => self.immediate(work),
            outcome => outcome,
        }
    }

    pub fn read<T>(&self, work: impl Fn(&Connection) -> Result<T, StoreError>) -> Result<T, StoreError> {
        let began = Instant::now();
        loop {
            let busy = match self.connection(&mut self.lock()).and_then(|connection| work(connection)) {
                Err(busy @ StoreError::Busy { .. }) => busy,
                outcome => return outcome,
            };
            self.pause(began, busy)?;
        }
    }

    pub fn hurry(&self) {
        self.hurried.store(true, Ordering::Release);
    }

    pub fn close(&self) -> Result<(), StoreError> {
        let State::Open(connection) = mem::replace(&mut *self.lock(), State::Closed) else {
            return Ok(());
        };
        let checkpoint = connection.execute_batch("PRAGMA wal_checkpoint(TRUNCATE);");
        connection.close().map_err(|(_, error)| error)?;
        Ok(checkpoint?)
    }

    fn lock(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn connection<'a>(&self, state: &'a mut State) -> Result<&'a mut Connection, StoreError> {
        if matches!(state, State::Unopened) {
            *state = State::Open(self.connect()?);
        }
        match state {
            State::Open(connection) => Ok(connection),
            State::Unopened | State::Closed => Err(StoreError::Sql { detail: "the router state database was closed for shutdown".to_owned() }),
        }
    }

    fn pause(&self, began: Instant, busy: StoreError) -> Result<(), StoreError> {
        let patience = if self.hurried.load(Ordering::Acquire) { HURRIED_TIMEOUT } else { BUSY_TIMEOUT };
        if began.elapsed() >= patience {
            return Err(busy);
        }
        thread::sleep(BUSY_PAUSE);
        Ok(())
    }

    fn connect(&self) -> Result<Connection, StoreError> {
        let open_error = |error: rusqlite::Error| StoreError::Open { path: self.path.clone(), detail: error.to_string() };
        let connection = Connection::open(&self.path).map_err(open_error)?;
        connection.busy_timeout(BUSY_SLICE).map_err(open_error)?;
        enter_wal(&connection)?;
        connection.execute_batch("PRAGMA synchronous=NORMAL;")?;
        schema::ensure(&connection)?;
        Ok(connection)
    }
}

// Every router switches state.db to WAL, so SQLITE_BUSY (returned at once, without the busy handler) means another one is mid-switch; this connection follows on its next transaction.
fn enter_wal(connection: &Connection) -> Result<(), StoreError> {
    match connection.execute_batch("PRAGMA journal_mode=WAL;") {
        Err(error) if is_busy(&error) => Ok(()),
        outcome => Ok(outcome?),
    }
}

fn is_busy(error: &rusqlite::Error) -> bool {
    matches!(error.sqlite_error_code(), Some(ErrorCode::DatabaseBusy | ErrorCode::DatabaseLocked))
}

impl From<rusqlite::Error> for StoreError {
    fn from(error: rusqlite::Error) -> Self {
        if is_busy(&error) { StoreError::Busy { detail: error.to_string() } } else { StoreError::Sql { detail: error.to_string() } }
    }
}
