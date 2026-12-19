use std::collections::BTreeMap;
use std::ffi::OsString;
use std::process::ExitCode;
use std::sync::Arc;
use std::sync::mpsc::{self, RecvTimeoutError};
use std::time::Duration;
use std::{fmt, fs, io, panic, thread};

use rhino_mcp_router::app::dispatch::{Dispatcher, DispatcherParts};
use rhino_mcp_router::app::slots::{SlotManager, SlotManagerParts};
use rhino_mcp_router::cancel::Shutdown;
use rhino_mcp_router::config::{Config, ConfigError, Parsed};
use rhino_mcp_router::domain::errors::PlatformError;
use rhino_mcp_router::infra::crash::CrashFinder;
use rhino_mcp_router::infra::platform::{self, Locator};
use rhino_mcp_router::infra::rhino::RhinoClient;
use rhino_mcp_router::infra::store::Store;
use rhino_mcp_router::logging;
use rhino_mcp_router::mcp::catalog::Catalog;
use rhino_mcp_router::mcp::server::{Server, ServerParts};
use rhino_mcp_router::mcp::writer::Writer;
use rhino_mcp_router::{SERVER_NAME, VERSION, log_error, log_info, log_warn};

const CLOSE_ALL_BUDGET: Duration = Duration::from_secs(3);
const CLOSE_ALL_WAIT: Duration = CLOSE_ALL_BUDGET.saturating_add(Duration::from_millis(500));
const DRAIN_BUDGET: Duration = Duration::from_millis(500);

enum StartupError {
    Config(ConfigError),
    Identity(PlatformError),
    Thread { name: &'static str, error: io::Error },
}

impl fmt::Display for StartupError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            StartupError::Config(error) => error.fmt(f),
            StartupError::Identity(error) => write!(f, "cannot identify the router process: {error}"),
            StartupError::Thread { name, error } => write!(f, "cannot start the {name} thread: {error}"),
        }
    }
}

fn main() -> ExitCode {
    panic::set_hook(Box::new(|panic| log_error!("thread '{}' {panic}", thread::current().name().unwrap_or("unnamed"))));
    let shutdown = Shutdown::new();
    if let Err(error) = platform::watch_shutdown_signals(&shutdown) {
        log_error!("{error}; a signal will end the router without stopping its Rhinos");
    }
    match run(&shutdown) {
        Ok(()) => ExitCode::SUCCESS,
        Err(error) => {
            log_error!("{error}");
            ExitCode::FAILURE
        }
    }
}

fn run(shutdown: &Shutdown) -> Result<(), StartupError> {
    let args: Vec<OsString> = std::env::args_os().skip(1).collect();
    let env: BTreeMap<OsString, OsString> = std::env::vars_os().collect();
    let Parsed { config, warnings } = Config::parse(&args, &env, platform::app_data_dir().as_deref()).map_err(StartupError::Config)?;
    let Config { default_version, startup_timeout, tool_timeout, overrides, home, log_level } = config;
    logging::set_max_level(log_level);
    for warning in &warnings {
        log_warn!("{warning}");
    }
    let router = platform::current_process().map_err(StartupError::Identity)?;
    let listeners = home.listeners();
    if let Err(error) = fs::create_dir_all(&listeners) {
        log_error!("cannot create {}: {error}", listeners.display());
    }
    log_info!("{SERVER_NAME} {VERSION} starting (pid {}, home {})", router.pid, home.base().display());

    let client = RhinoClient::new();
    let crash = CrashFinder::new(platform::known_dirs);
    let slots = Arc::new(SlotManager::new(SlotManagerParts {
        router,
        store: Store::open(home.state_db()),
        home,
        locator: Locator::new(overrides),
        client: client.clone(),
        crash: crash.clone(),
        startup_timeout,
        default_version,
    }));
    let dispatcher = Arc::new(Dispatcher::new(DispatcherParts { slots: Arc::clone(&slots), client, crash, tool_timeout }));
    let writer = Writer::spawn(shutdown.clone()).map_err(|error| StartupError::Thread { name: "stdout", error })?;
    warm_up(&slots, shutdown);
    let server = Server::new(ServerParts { catalog: Catalog::load(), dispatcher, writer: writer.clone(), shutdown: shutdown.clone() });
    server.start().map_err(|error| StartupError::Thread { name: "stdin", error })?;

    let cause = shutdown.wait();
    log_info!("shutting down: {cause}");
    close_all(&slots);
    writer.drain(DRAIN_BUDGET);
    log_info!("stopped");
    shutdown.finish();
    Ok(())
}

fn warm_up(slots: &Arc<SlotManager>, shutdown: &Shutdown) {
    let slots = Arc::clone(slots);
    let cancel = shutdown.token();
    if let Err(error) = thread::Builder::new().name("warm-up".to_owned()).spawn(move || slots.warm_up(&cancel)) {
        log_warn!("cannot start the warm-up thread: {error}");
    }
}

fn close_all(slots: &Arc<SlotManager>) {
    let (done, finished) = mpsc::channel();
    let closing = Arc::clone(slots);
    let started = thread::Builder::new().name("close-all".to_owned()).spawn(move || {
        closing.close_all(CLOSE_ALL_BUDGET);
        let _ = done.send(());
    });
    match started.map(|_| finished.recv_timeout(CLOSE_ALL_WAIT)) {
        Ok(Ok(())) => {}
        Ok(Err(RecvTimeoutError::Timeout)) => log_warn!("closing slots overran its {}s budget; exiting anyway", CLOSE_ALL_BUDGET.as_secs()),
        Ok(Err(RecvTimeoutError::Disconnected)) => log_error!("closing slots stopped before it finished; exiting anyway"),
        Err(error) => {
            log_warn!("cannot start the close-all thread ({error}); closing on the main thread");
            slots.close_all(CLOSE_ALL_BUDGET);
        }
    }
}
