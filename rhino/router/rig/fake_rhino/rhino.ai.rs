use std::collections::BTreeMap;
use std::convert::Infallible;
use std::fs;
use std::io::{self, Write};
use std::path::PathBuf;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::thread;
use std::time::Duration;

use crate::common::files::{self, Notice};
use crate::common::journal::{Event, ExitReason, Journal, Start};
use crate::common::{Context, RigError, RigResult};
use crate::config::Config;
use crate::listener::{Handler, Running, Sockets};
use crate::mode::Behavior;
use crate::plugin;

const FIRST_PORT: u16 = 10_500;
const CRASH_EXIT_CODE: i32 = 70;
const QUIT_DELAY: Duration = Duration::from_millis(200);

pub struct Rhino {
    pid: u32,
    config: Config,
    journal: Journal,
    listeners_dir: PathBuf,
    open: Mutex<BTreeMap<u16, Running>>,
}

pub fn run(config: Config) -> RigResult<Infallible> {
    let pid = std::process::id();
    let journal = Journal::create(&config.home, pid)?;
    journal.record(Event::Started {
        start: config.start,
        autostart: config.autostart,
        mode: config.mode.clone(),
        version: config.version.clone(),
        tag: config.tag.clone(),
    })?;
    let listeners_dir = config.home.join("ai").join("listeners");
    if !config.behavior.foreign {
        fs::create_dir_all(&listeners_dir).context(format!("create {}", listeners_dir.display()))?;
    }
    let heartbeat = config.heartbeat;
    let rhino = Arc::new(Rhino { pid, config, journal, listeners_dir, open: Mutex::default() });
    rhino.boot()?;
    loop {
        thread::sleep(heartbeat);
        rhino.heartbeat();
    }
}

impl Rhino {
    pub fn pid(&self) -> u32 {
        self.pid
    }

    pub fn behavior(&self) -> &Behavior {
        &self.config.behavior
    }

    fn writes_files(&self) -> bool {
        !self.config.behavior.foreign
    }

    fn announces(&self) -> bool {
        self.writes_files() && !self.config.behavior.no_announce
    }

    fn open(&self) -> MutexGuard<'_, BTreeMap<u16, Running>> {
        self.open.lock().unwrap_or_else(PoisonError::into_inner)
    }

    pub fn record(&self, event: Event) {
        if let Err(error) = self.journal.record(event) {
            let _ = writeln!(io::stderr(), "fake-rhino {}: journal: {error}", self.pid);
        }
    }

    fn boot(self: &Arc<Self>) -> RigResult<()> {
        if self.config.behavior.foreign {
            let port = self.config.autostart.context("foreign mode needs a port")?;
            if let Err(error) = self.listen(port, false) {
                let _ = writeln!(io::stderr(), "fake-rhino {}: listen on {port}: {error}", self.pid);
                self.record(Event::BindFailed { port });
                self.exit(ExitReason::BindFailed, 1);
            }
            return Ok(());
        }
        if let (Some(delay), Start::RunScript | Start::Host) = (self.config.behavior.slow_start, self.config.start) {
            thread::sleep(delay);
        }
        match (self.config.start, self.config.autostart) {
            (Start::User, _) => {
                self.listen_on_next_port(false).context("listen")?;
            }
            (Start::RunScript, Some(reserved)) => self.run_script(reserved),
            (Start::Host, Some(port)) => self.host(port)?,
            (Start::RunScript | Start::Host, None) => return Err(RigError::new("a launched fake Rhino needs a port")),
        }
        Ok(())
    }

    fn run_script(self: &Arc<Self>, reserved: u16) {
        let early = if self.config.early.is_zero() { None } else { self.listen_on_next_port(true).ok() };
        thread::sleep(self.config.early);
        if let Some(code) = self.config.behavior.exit_early {
            self.exit(ExitReason::ExitEarly, i32::from(code));
        }
        if let Some(port) = early {
            self.stop(port, true);
        }
        if self.listen(reserved, false).is_err() {
            self.record(Event::BindFailed { port: reserved });
        }
    }

    fn host(self: &Arc<Self>, port: u16) -> RigResult<()> {
        if self.listen(port, false).is_err() {
            self.record(Event::BindFailed { port });
            self.exit(ExitReason::BindFailed, 1);
        }
        let mut stdout = io::stdout();
        writeln!(stdout, "rhino-mcp-host: READY port {port} pid {}", self.pid).and_then(|()| stdout.flush()).context("announce readiness")?;
        let rhino = Arc::clone(self);
        thread::Builder::new()
            .name("stdin".to_owned())
            .spawn(move || {
                let _ = io::copy(&mut io::stdin().lock(), &mut io::sink());
                rhino.stop_all(true);
                rhino.exit(ExitReason::StdinClosed, 0);
            })
            .context("watch stdin")?;
        Ok(())
    }

    pub fn listen(self: &Arc<Self>, port: u16, hold_calls: bool) -> io::Result<u16> {
        let sockets = Sockets::bind(port)?;
        let port = sockets.port();
        let rhino = Arc::clone(self);
        let handler: Handler = Arc::new(move |stream, family, stopped| plugin::serve(&rhino, port, hold_calls, stream, family, stopped));
        let running = Running::start(sockets, &handler)?;
        self.open().insert(port, running);
        let announced = self.announces() && self.write(Notice::Announcement, port);
        self.record(Event::Listening { port, announced });
        Ok(port)
    }

    pub fn listen_on_next_port(self: &Arc<Self>, hold_calls: bool) -> io::Result<u16> {
        let candidate = self.open().keys().next_back().map_or(FIRST_PORT, |highest| highest.saturating_add(1));
        self.listen(candidate, hold_calls).or_else(|_| self.listen(0, hold_calls))
    }

    pub fn stop(&self, port: u16, departure: bool) -> bool {
        let Some(running) = self.open().remove(&port) else {
            return false;
        };
        let departed = departure && self.writes_files() && self.write(Notice::Departure, port);
        running.stop();
        self.record(Event::Stopped { port, departure: departed });
        true
    }

    fn stop_all(&self, departure: bool) {
        let ports: Vec<u16> = self.open().keys().copied().collect();
        for port in ports {
            self.stop(port, departure);
        }
    }

    fn write(&self, notice: Notice, port: u16) -> bool {
        match files::write_notice(&self.listeners_dir, notice, self.pid, port, &self.config.version) {
            Ok(_) => true,
            Err(error) => {
                let _ = writeln!(io::stderr(), "fake-rhino {}: {error}", self.pid);
                false
            }
        }
    }

    fn heartbeat(&self) {
        if self.announces() {
            let ports: Vec<u16> = self.open().keys().copied().collect();
            for port in ports {
                self.write(Notice::Announcement, port);
            }
        }
    }

    pub fn replace_document(self: &Arc<Self>, port: u16) {
        if self.stop(port, true) && self.listen(port, false).is_err() {
            self.record(Event::BindFailed { port });
        }
    }

    pub fn schedule_quit(self: &Arc<Self>) {
        let rhino = Arc::clone(self);
        let _detached = thread::Builder::new().name("quit".to_owned()).spawn(move || {
            thread::sleep(QUIT_DELAY);
            rhino.stop_all(true);
            rhino.exit(ExitReason::Quit, 0);
        });
    }

    pub fn crash(&self) -> ! {
        self.exit(ExitReason::Crash, CRASH_EXIT_CODE)
    }

    fn exit(&self, reason: ExitReason, code: i32) -> ! {
        self.record(Event::Exiting { reason });
        std::process::exit(code)
    }
}
