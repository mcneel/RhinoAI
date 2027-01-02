use std::collections::{BTreeMap, BTreeSet};
use std::fs::{File, OpenOptions};
use std::io::Write;
use std::path::PathBuf;
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use rhino_mcp_router::infra::store::schema::ANIMALS;
use rusqlite::types::Value as Cell;
use serde_json::{Map, Value, json};

#[cfg(unix)]
use crate::common::process::Signal;
use crate::common::state_db::{self, Row, WriteLock};
use crate::common::{FAKE_HEARTBEAT_MS_ENV, REPLY_TIMEOUT, RequestId, Rig, RigResult, RouterProcess, SPAWN_TIMEOUT, SlotView, UserRhino, files, net, process};
use crate::rng::Rng;

pub const EXIT_BUDGET: Duration = Duration::from_secs(5);
pub const PROCESS_EXIT: Duration = Duration::from_secs(10);
const ROUTER_ARGS: [&str; 4] = ["--startup-timeout", "8", "--tool-timeout", "5"];
const EXPLICIT_CALL: Duration = Duration::from_secs(25);
const MAX_PENDING: usize = 8;
const MAX_FAKES: usize = 14;
const MAX_USERS: usize = 3;
const MAX_SQUATTERS: usize = 2;
const AUDIT_EVERY: Duration = Duration::from_millis(500);
const BOUNDS_EVERY: Duration = Duration::from_secs(5);

#[derive(Clone, Debug)]
pub struct Settings {
    pub seconds: u64,
    pub seed: u64,
    pub routers: usize,
    pub router_exe: PathBuf,
    pub fake_exe: PathBuf,
    pub without: BTreeSet<String>,
}

pub fn action_labels() -> Vec<&'static str> {
    ACTIONS.iter().map(|(_, action)| action.label()).collect()
}

#[derive(Clone, PartialEq, Debug)]
pub enum Request {
    List,
    Spawn(Value),
    Close(String),
    Call { tool: &'static str, slot: Option<String>, script: Option<&'static str> },
}

impl Request {
    fn tool_call(&self) -> (&'static str, Value) {
        match self {
            Request::List => ("list_slots", json!({})),
            Request::Spawn(version) => ("spawn_slot", json!({"version": version})),
            Request::Close(slot) => ("close_slot", json!({"slot": slot})),
            Request::Call { tool, slot, script } => {
                let mut arguments = Map::new();
                if let Some(slot) = slot {
                    arguments.insert("slot".to_owned(), json!(slot));
                }
                if let Some(script) = script {
                    arguments.insert("script".to_owned(), json!(script));
                }
                (tool, Value::Object(arguments))
            }
        }
    }

    fn patience(&self) -> Duration {
        match self {
            Request::List => REPLY_TIMEOUT,
            Request::Call { slot: Some(_), .. } => EXPLICIT_CALL,
            Request::Spawn(_) | Request::Close(_) | Request::Call { slot: None, .. } => SPAWN_TIMEOUT,
        }
    }
}

#[derive(Clone, Debug)]
pub struct Pending {
    pub request: Request,
    pub sent: Instant,
    pub deadline: Instant,
    pub cancelled: bool,
}

pub struct Live {
    pub process: RouterProcess,
    pub pending: BTreeMap<RequestId, Pending>,
    pub reported_problems: usize,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Ending {
    InputClosed,
    #[cfg(unix)]
    Signal(Signal),
}

#[derive(Clone, Debug)]
pub struct KilledRouter {
    pub pid: u32,
    pub at: Instant,
}

#[derive(Clone, Debug)]
pub struct Violation {
    pub invariant: &'static str,
    pub detail: String,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Action {
    List,
    Spawn,
    Close,
    CallSlotless,
    CallExplicit,
    Cancel,
    UserStart,
    UserKill,
    FakeKill,
    RouterKill,
    RouterExit,
    RouterStart,
    Garbage,
    ForeignRow,
    Wipe,
    LaunchMode,
    Squat,
    ReapOrphans,
    DbLock,
}

const ACTIONS: [(u64, Action); 19] = [
    (15, Action::List),
    (8, Action::Spawn),
    (5, Action::Close),
    (15, Action::CallSlotless),
    (20, Action::CallExplicit),
    (4, Action::Cancel),
    (2, Action::UserStart),
    (1, Action::UserKill),
    (2, Action::FakeKill),
    (1, Action::RouterKill),
    (2, Action::RouterExit),
    (6, Action::RouterStart),
    (2, Action::Garbage),
    (1, Action::ForeignRow),
    (1, Action::Wipe),
    (2, Action::LaunchMode),
    (1, Action::Squat),
    (1, Action::ReapOrphans),
    (1, Action::DbLock),
];

const VERSIONS: [(u64, &str); 6] = [(3, "8"), (3, "9"), (1, "WIP"), (1, "BETA"), (1, "garbage"), (1, "number")];
const SLOTLESS: [(u64, (&str, Option<&str>)); 5] = [
    (6, ("run_python", Some("print(1)"))),
    (2, ("run_python", Some("sleep:300"))),
    (2, ("list_objects", None)),
    (2, ("get_selection", None)),
    (1, ("g2_start", None)),
];
const SCRIPTS: [(u64, &str); 15] = [
    (40, "print(1)"),
    (8, "sleep:300"),
    (3, "sleep:7000"),
    (4, "drop"),
    (3, "gone"),
    (3, "unbind"),
    (3, "crash"),
    (4, "iserror"),
    (4, "multi"),
    (3, "empty"),
    (3, "image_first"),
    (3, "status:500"),
    (2, "html"),
    (2, "sse"),
    (3, "replace_doc"),
];
const LAUNCH_MODES: [(u64, &str); 8] = [
    (6, ""),
    (2, "slow_start:2000"),
    (1, "slow_start:12000"),
    (1, "exit_early:3"),
    (1, "no_announce"),
    (1, "refuse_spawn"),
    (1, "slow_spawn:10000"),
    (1, "multi"),
];

impl Action {
    fn label(self) -> &'static str {
        match self {
            Action::List => "list",
            Action::Spawn => "spawn",
            Action::Close => "close",
            Action::CallSlotless => "call-slotless",
            Action::CallExplicit => "call-explicit",
            Action::Cancel => "cancel",
            Action::UserStart => "user-start",
            Action::UserKill => "user-kill",
            Action::FakeKill => "fake-kill",
            Action::RouterKill => "router-kill",
            Action::RouterExit => "router-exit",
            Action::RouterStart => "router-start",
            Action::Garbage => "garbage-files",
            Action::ForeignRow => "foreign-row",
            Action::Wipe => "csharp-wipe",
            Action::LaunchMode => "launch-mode",
            Action::Squat => "squat",
            Action::ReapOrphans => "reap-orphans",
            Action::DbLock => "db-lock",
        }
    }
}

pub struct World {
    pub rig: Rig,
    pub rng: Rng,
    pub routers: Vec<Option<Live>>,
    pub users: Vec<UserRhino>,
    pub squatters: Vec<UserRhino>,
    pub licensed: BTreeSet<u32>,
    pub closing: BTreeSet<(String, u32)>,
    pub lost_listener: BTreeSet<u32>,
    pub listed_pids: BTreeSet<u32>,
    pub names: BTreeMap<String, (u32, u16)>,
    pub slots: BTreeMap<String, SlotView>,
    pub planted: Vec<Row>,
    pub killed_routers: Vec<KilledRouter>,
    pub reported_dead: BTreeSet<u32>,
    pub reported_duplicates: BTreeSet<(u32, u16)>,
    pub alive_fakes: usize,
    pub violations: Vec<Violation>,
    pub counts: BTreeMap<&'static str, u64>,
    pub checked: u64,
    pub log: Option<File>,
    pub last_audit: Instant,
    pub last_bounds: Instant,
    pub serial: u64,
    pub without: BTreeSet<String>,
    pub db_lock: Option<(WriteLock, Instant)>,
}

impl World {
    pub fn new(settings: &Settings) -> RigResult<World> {
        let rig = Rig::new("batter", &settings.router_exe, &settings.fake_exe)?;
        let log = OpenOptions::new().create(true).append(true).open(rig.home().log("batter-actions.log")).ok();
        let mut world = World {
            rig,
            rng: Rng::new(settings.seed),
            routers: Vec::new(),
            users: Vec::new(),
            squatters: Vec::new(),
            licensed: BTreeSet::new(),
            closing: BTreeSet::new(),
            lost_listener: BTreeSet::new(),
            listed_pids: BTreeSet::new(),
            names: BTreeMap::new(),
            slots: BTreeMap::new(),
            planted: Vec::new(),
            killed_routers: Vec::new(),
            reported_dead: BTreeSet::new(),
            reported_duplicates: BTreeSet::new(),
            alive_fakes: 0,
            violations: Vec::new(),
            counts: BTreeMap::new(),
            checked: 0,
            log,
            last_audit: Instant::now(),
            last_bounds: Instant::now(),
            serial: 0,
            without: settings.without.clone(),
            db_lock: None,
        };
        for _ in 0..settings.routers {
            let live = world.start_router()?;
            world.routers.push(Some(live));
        }
        world.users.push(world.rig.user_rhino("8")?);
        Ok(world)
    }

    pub fn note(&mut self, line: &str) {
        let at = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |since| since.as_millis());
        if let Some(log) = self.log.as_mut() {
            let _ = writeln!(log, "{at} {line}");
        }
    }

    pub fn violation(&mut self, invariant: &'static str, detail: String) {
        self.note(&format!("VIOLATION {invariant}: {detail}"));
        let shown = self.violations.iter().filter(|seen| seen.invariant == invariant).count();
        if shown < 3 {
            let _ = writeln!(std::io::stdout(), "VIOLATION {invariant}: {detail}");
        }
        self.violations.push(Violation { invariant, detail });
    }

    fn start_router(&mut self) -> RigResult<Live> {
        let process = self.rig.router(&ROUTER_ARGS, &[(FAKE_HEARTBEAT_MS_ENV, "3000")])?;
        self.note(&format!("started {} pid {}", process.tag(), process.pid()));
        Ok(Live { process, pending: BTreeMap::new(), reported_problems: 0 })
    }

    pub fn live_tags(&self) -> BTreeSet<String> {
        self.routers.iter().flatten().map(|live| live.process.tag().to_owned()).collect()
    }

    fn live_indexes(&self) -> Vec<usize> {
        self.routers.iter().enumerate().filter(|(_, live)| live.is_some()).map(|(index, _)| index).collect()
    }

    fn random_live(&mut self) -> Option<usize> {
        let live = self.live_indexes();
        self.rng.pick(&live).copied()
    }

    pub fn tag_of(&self, index: usize) -> String {
        self.routers.get(index).and_then(Option::as_ref).map_or_else(|| format!("router#{index}"), |live| live.process.tag().to_owned())
    }

    fn send(&mut self, index: usize, request: Request) -> bool {
        let Some(live) = self.routers.get_mut(index).and_then(Option::as_mut) else {
            return false;
        };
        if live.pending.len() >= MAX_PENDING {
            return false;
        }
        let (tool, arguments) = request.tool_call();
        let sent = Instant::now();
        match live.process.send_tool(tool, arguments) {
            Ok(id) => {
                let deadline = sent + request.patience();
                let line = format!("{} #{} {request:?}", live.process.tag(), id.json());
                live.pending.insert(id, Pending { request, sent, deadline, cancelled: false });
                self.note(&line);
                true
            }
            Err(error) => {
                let line = format!("{} refused a request: {error}", live.process.tag());
                self.note(&line);
                false
            }
        }
    }

    pub fn step(&mut self) {
        if self.db_lock.as_ref().is_some_and(|(_, until)| Instant::now() >= *until) {
            self.release_db_lock();
        }
        let Some(action) = self.rng.weighted(&ACTIONS).copied() else {
            return;
        };
        if self.without.contains(action.label()) {
            return;
        }
        let done = match action {
            Action::List => self.random_live().is_some_and(|index| self.send(index, Request::List)),
            Action::Spawn => self.spawn(),
            Action::Close => self.close(),
            Action::CallSlotless => self.call_slotless(),
            Action::CallExplicit => self.call_explicit(),
            Action::Cancel => self.cancel(),
            Action::UserStart => self.user_start(),
            Action::UserKill => self.user_kill(),
            Action::FakeKill => self.fake_kill(),
            Action::RouterKill => self.router_kill(),
            Action::RouterExit => self.router_exit(),
            Action::RouterStart => self.router_start(),
            Action::Garbage => self.garbage(),
            Action::ForeignRow => self.foreign_row(),
            Action::Wipe => self.wipe(),
            Action::LaunchMode => self.launch_mode(),
            Action::Squat => self.squat(),
            Action::ReapOrphans => self.reap_orphans(),
            Action::DbLock => self.lock_db(),
        };
        if done {
            *self.counts.entry(action.label()).or_default() += 1;
        }
    }

    fn spawn(&mut self) -> bool {
        if self.alive_fakes >= MAX_FAKES {
            return false;
        }
        let Some(index) = self.random_live() else {
            return false;
        };
        let version = match self.rng.weighted(&VERSIONS).copied() {
            Some("number") => json!(9),
            Some(token) => json!(token),
            None => return false,
        };
        self.send(index, Request::Spawn(version))
    }

    fn close(&mut self) -> bool {
        let Some(index) = self.random_live() else {
            return false;
        };
        let known: Vec<String> = self.slots.keys().cloned().collect();
        let slot = match self.rng.pick(&known) {
            Some(slot) if self.rng.percent(85) => slot.clone(),
            _ => format!("unknown-{}", self.rng.below(1000)),
        };
        if let Some((pid, _)) = self.names.get(&slot).copied() {
            let tag = self.tag_of(index);
            self.closing.insert((tag, pid));
        }
        self.send(index, Request::Close(slot))
    }

    fn call_slotless(&mut self) -> bool {
        if self.alive_fakes >= MAX_FAKES {
            return false;
        }
        let Some(index) = self.random_live() else {
            return false;
        };
        let Some((tool, script)) = self.rng.weighted(&SLOTLESS).copied() else {
            return false;
        };
        self.send(index, Request::Call { tool, slot: None, script })
    }

    fn call_explicit(&mut self) -> bool {
        let Some(index) = self.random_live() else {
            return false;
        };
        let known: Vec<String> = self.slots.keys().cloned().collect();
        let Some(slot) = self.rng.pick(&known).cloned() else {
            return false;
        };
        let (tool, script) = match self.rng.below(10) {
            0 => ("get_viewport_image", None),
            1 => ("g2_start", None),
            _ => ("run_python", self.rng.weighted(&SCRIPTS).copied()),
        };
        if let Some((pid, _)) = self.names.get(&slot).copied() {
            match script {
                Some("crash") => {
                    self.licensed.insert(pid);
                }
                Some("gone" | "unbind" | "replace_doc") => {
                    self.lost_listener.insert(pid);
                }
                _ => {}
            }
        }
        self.send(index, Request::Call { tool, slot: Some(slot), script })
    }

    fn cancel(&mut self) -> bool {
        let Some(index) = self.random_live() else {
            return false;
        };
        let Some(live) = self.routers.get_mut(index).and_then(Option::as_mut) else {
            return false;
        };
        let open: Vec<RequestId> = live.pending.iter().filter(|(_, pending)| !pending.cancelled).map(|(id, _)| *id).collect();
        let Some(id) = self.rng.pick(&open).copied() else {
            return false;
        };
        let Some(live) = self.routers.get_mut(index).and_then(Option::as_mut) else {
            return false;
        };
        if live.process.notify("notifications/cancelled", json!({"requestId": id.json(), "reason": "batter"})).is_err() {
            return false;
        }
        if let Some(pending) = live.pending.get_mut(&id) {
            pending.cancelled = true;
        }
        let line = format!("{} cancelled #{}", live.process.tag(), id.json());
        self.note(&line);
        true
    }

    fn user_start(&mut self) -> bool {
        if self.users.len() >= MAX_USERS {
            return false;
        }
        let version = if self.rng.percent(50) { "8" } else { "9" };
        match self.rig.user_rhino(version) {
            Ok(user) => {
                self.note(&format!("user Rhino {} on {}", user.pid(), user.port()));
                self.users.push(user);
                true
            }
            Err(error) => {
                self.note(&format!("user Rhino did not start: {error}"));
                false
            }
        }
    }

    fn user_kill(&mut self) -> bool {
        if self.users.is_empty() {
            return false;
        }
        let index = self.rng.below(self.users.len());
        if index >= self.users.len() {
            return false;
        }
        let user = self.users.swap_remove(index);
        self.licensed.insert(user.pid());
        self.note(&format!("killed user Rhino {}", user.pid()));
        drop(user);
        true
    }

    fn fake_kill(&mut self) -> bool {
        let Ok(fakes) = self.rig.fakes() else {
            return false;
        };
        let launched: Vec<u32> =
            fakes.iter().filter(|fake| fake.launched_by_router() && !self.reported_dead.contains(&fake.pid)).map(|fake| fake.pid).collect();
        let Some(pid) = self.rng.pick(&launched).copied() else {
            return false;
        };
        if !process::alive(pid) || !process::is_fake(pid) {
            return false;
        }
        self.licensed.insert(pid);
        self.note(&format!("killed launched Rhino {pid}"));
        process::kill(pid).is_ok()
    }

    fn router_kill(&mut self) -> bool {
        let Some(index) = self.random_live() else {
            return false;
        };
        let Some(mut live) = self.routers.get_mut(index).and_then(Option::take) else {
            return false;
        };
        let pid = live.process.pid();
        let tag = live.process.tag().to_owned();
        let _ = live.process.kill();
        self.killed_routers.push(KilledRouter { pid, at: Instant::now() });
        self.note(&format!("killed {tag} pid {pid}"));
        true
    }

    fn router_exit(&mut self) -> bool {
        let Some(index) = self.random_live() else {
            return false;
        };
        #[cfg(unix)]
        let endings = [Ending::InputClosed, Ending::Signal(Signal::Term), Ending::Signal(Signal::Int), Ending::Signal(Signal::Hup)];
        #[cfg(not(unix))]
        let endings = [Ending::InputClosed];
        let ending = self.rng.pick(&endings).copied().unwrap_or(Ending::InputClosed);
        self.end_router(index, ending);
        true
    }

    pub fn end_router(&mut self, index: usize, ending: Ending) {
        let Some(live) = self.routers.get_mut(index).and_then(Option::take) else {
            return;
        };
        let tag = live.process.tag().to_owned();
        let pid = live.process.pid();
        self.note(&format!("ending {tag} pid {pid} by {ending:?}"));
        let outcome = match ending {
            Ending::InputClosed => live.process.finish(EXIT_BUDGET),
            #[cfg(unix)]
            Ending::Signal(signal) => live.process.stop_with(signal, EXIT_BUDGET),
        };
        match outcome {
            Ok(exit) if exit.status.success() => {}
            Ok(exit) => self.violation("I8", format!("{tag} exited with {} after {ending:?}", exit.status)),
            Err(error) => self.violation("I8", format!("{tag} after {ending:?}: {error}")),
        }
        let fakes = self.rig.fakes_tagged(&tag).unwrap_or_default();
        for fake in fakes {
            if process::alive(fake.pid) && process::wait_dead(fake.pid, PROCESS_EXIT).is_err() {
                self.violation("I2", format!("Rhino {} launched by {tag} outlived its {ending:?} exit", fake.pid));
                self.licensed.insert(fake.pid);
                let _ = process::kill(fake.pid);
            }
        }
        if self.db_lock.is_some() {
            self.note(&format!("{tag} exited while state.db was locked, so its rows may stay until another router re-homes them"));
            return;
        }
        let owned: Vec<Row> =
            state_db::rows(self.rig.home()).unwrap_or_default().into_iter().filter(|row| row.router_pid() == Some(i64::from(pid)) && !row.adopted()).collect();
        if !owned.is_empty() {
            self.violation("I2", format!("{tag} left its rows after a {ending:?} exit: {owned:?}"));
        }
    }

    fn router_start(&mut self) -> bool {
        let Some(index) = self.routers.iter().position(Option::is_none) else {
            return false;
        };
        match self.start_router() {
            Ok(live) => {
                if let Some(entry) = self.routers.get_mut(index) {
                    *entry = Some(live);
                }
                true
            }
            Err(error) => {
                self.note(&format!("router did not start: {error}"));
                false
            }
        }
    }

    fn garbage(&mut self) -> bool {
        self.serial += 1;
        let serial = self.serial;
        let home = self.rig.home();
        let written = match self.rng.below(3) {
            0 => files::garbage(home, &format!("garbage-{serial}.json"), b"{\"v\":1,\"pid\":"),
            1 => {
                let pid = process::dead_pids(1).first().copied().unwrap_or(99_999);
                net::closed_port().and_then(|port| files::announce(home, pid, port, "9"))
            }
            _ => {
                let pid = process::dead_pids(1).first().copied().unwrap_or(99_999);
                files::depart(home, pid, 20_000 + u16::try_from(serial % 10_000).unwrap_or(0), "8")
            }
        };
        written.is_ok()
    }

    fn foreign_row(&mut self) -> bool {
        if self.db_lock.is_some() {
            return false;
        }
        self.serial += 1;
        let free: Vec<&str> = ANIMALS.iter().copied().filter(|name| !self.names.contains_key(*name)).collect();
        let slot_id = match self.rng.pick(&free) {
            Some(name) if self.rng.percent(50) => (*name).to_owned(),
            _ => format!("foreign-{}", self.serial),
        };
        let owner = Cell::Integer(i64::from(std::process::id()));
        let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |since| since.as_millis());
        let started = Cell::Integer(i64::try_from(now).unwrap_or(i64::MAX).saturating_sub(60_000));
        let port = Cell::Integer(i64::try_from(self.rng.between(20_000, 30_000)).unwrap_or(20_000));
        let (version, port, pid, status) = match self.rng.below(3) {
            0 => ("8", Cell::Null, Cell::Null, "ready"),
            1 => ("9", port, owner.clone(), "suspended"),
            _ => ("WIP", port, Cell::Null, "launching"),
        };
        let row = Row {
            slot_id: Cell::Text(slot_id),
            version: Cell::Text(version.to_owned()),
            port,
            pid,
            status: Cell::Text(status.to_owned()),
            adopted: Cell::Integer(0),
            started_at: started,
            router_pid: owner,
        };
        if state_db::insert(self.rig.home(), &row).is_err() {
            return false;
        }
        self.note(&format!("planted {row:?}"));
        self.planted.push(row);
        true
    }

    fn wipe(&mut self) -> bool {
        if self.db_lock.is_some() {
            return false;
        }
        let own: Vec<(usize, Vec<SlotView>)> = self
            .live_indexes()
            .into_iter()
            .map(|index| {
                let tag = self.tag_of(index);
                let mine = self.slots.values().filter(|slot| !slot.adopted && self.launched_by(slot.pid).as_deref() == Some(tag.as_str())).cloned().collect();
                (index, mine)
            })
            .collect();
        if state_db::wipe_like_csharp(self.rig.home()).is_err() {
            return false;
        }
        self.note("wiped the slots table like a C# router with another stamp");
        self.planted.clear();
        for (index, mine) in own {
            let listed = match self.routers.get_mut(index).and_then(Option::as_mut).map(|live| live.process.list_slots()) {
                Some(Ok(listed)) => listed,
                Some(Err(error)) => {
                    let tag = self.tag_of(index);
                    self.violation("I9", format!("{tag} could not list after a wipe: {error}"));
                    continue;
                }
                None => continue,
            };
            let lost: Vec<&SlotView> = mine
                .iter()
                .filter(|slot| {
                    self.settled(slot) && !listed.iter().any(|listed| listed.slot_id == slot.slot_id && (listed.pid, listed.port) == (slot.pid, slot.port))
                })
                .collect();
            let tag = self.tag_of(index);
            for slot in lost {
                self.violation("I9", format!("{tag} lost its slot {} after a wipe: {listed:?}", slot.slot_id));
            }
        }
        true
    }

    fn launch_mode(&mut self) -> bool {
        let Some(mode) = self.rng.weighted(&LAUNCH_MODES).copied() else {
            return false;
        };
        let home = self.rig.home();
        let changed = if mode.is_empty() { home.clear_launch_mode() } else { home.set_launch_mode(mode) };
        self.note(&format!("launch mode '{mode}'"));
        changed.is_ok()
    }

    fn squat(&mut self) -> bool {
        if self.squatters.len() >= MAX_SQUATTERS {
            return false;
        }
        let Ok(Some(port)) = state_db::launching_port(self.rig.home()) else {
            return false;
        };
        match self.rig.foreign_listener(port) {
            Ok(squatter) => {
                self.note(&format!("foreign listener {} squats on {port}", squatter.pid()));
                self.squatters.push(squatter);
                true
            }
            Err(_) => false,
        }
    }

    fn reap_orphans(&mut self) -> bool {
        let live = self.live_tags();
        let Ok(fakes) = self.rig.fakes() else {
            return false;
        };
        let mut reaped = false;
        for fake in fakes {
            let orphan = fake.tag().is_some_and(|tag| !live.contains(tag));
            if orphan && !self.reported_dead.contains(&fake.pid) && process::alive(fake.pid) && process::is_fake(fake.pid) {
                self.licensed.insert(fake.pid);
                reaped |= process::kill(fake.pid).is_ok();
            }
        }
        if self.squatters.len() >= MAX_SQUATTERS {
            for squatter in self.squatters.drain(..) {
                self.licensed.insert(squatter.pid());
            }
        }
        reaped
    }

    fn lock_db(&mut self) -> bool {
        if self.db_lock.is_some() {
            return false;
        }
        match state_db::hold_write_lock(self.rig.home()) {
            Ok(lock) => {
                let held = self.rng.millis(200, 2500);
                self.note(&format!("holding the state.db write lock for {held:?}"));
                self.db_lock = Some((lock, Instant::now() + held));
                true
            }
            Err(error) => {
                self.note(&format!("could not lock state.db: {error}"));
                false
            }
        }
    }

    fn release_db_lock(&mut self) {
        if self.db_lock.take().is_some() {
            self.note("released the state.db write lock");
        }
    }

    pub fn launched_by(&self, pid: u32) -> Option<String> {
        crate::common::journal::read(&self.rig.home().journals(), pid).ok().flatten().and_then(|log| log.tag().map(str::to_owned))
    }

    pub fn pause(&mut self) {
        thread::sleep(self.rng.millis(20, 80));
    }

    pub fn due_audit(&mut self) -> bool {
        if self.last_audit.elapsed() >= AUDIT_EVERY {
            self.last_audit = Instant::now();
            true
        } else {
            false
        }
    }

    pub fn due_bounds(&mut self) -> bool {
        if self.last_bounds.elapsed() >= BOUNDS_EVERY {
            self.last_bounds = Instant::now();
            true
        } else {
            false
        }
    }

    pub fn finish(&mut self) {
        self.release_db_lock();
        for index in self.live_indexes() {
            self.end_router(index, Ending::InputClosed);
        }
        for user in self.users.drain(..).chain(self.squatters.drain(..)) {
            self.licensed.insert(user.pid());
        }
        if !self.violations.is_empty() {
            self.rig.home().keep();
        }
    }
}
