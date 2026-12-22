use std::collections::BTreeSet;
use std::time::{Duration, Instant};

use rhino_mcp_router::domain::envelope::ErrorCode;
use serde_json::{Value, json};

use crate::common::journal::ExitReason;
use crate::common::state_db::{self, Row};
use crate::common::{RequestId, SlotView, ToolReply, files, process};
use crate::world::{Pending, Request, World};

const MAX_ROUTER_KIB: u64 = 300 * 1024;
const MAX_LISTENER_FILES: usize = 300;

impl World {
    pub fn poll(&mut self) {
        for index in 0..self.routers.len() {
            let mut answered: Vec<(Pending, Value)> = Vec::new();
            let mut overdue: Vec<(RequestId, Pending)> = Vec::new();
            let mut exited = None;
            if let Some(live) = self.routers.get_mut(index).and_then(Option::as_mut) {
                let now = Instant::now();
                let ids: Vec<RequestId> = live.pending.keys().copied().collect();
                for id in ids {
                    if live.process.has_response(id) {
                        let response = live.process.response(id, Duration::ZERO);
                        if let (Some(pending), Ok(response)) = (live.pending.remove(&id), response) {
                            answered.push((pending, response));
                        }
                    } else if live.pending.get(&id).is_some_and(|pending| pending.deadline <= now)
                        && let Some(pending) = live.pending.remove(&id)
                        && !pending.cancelled
                    {
                        overdue.push((id, pending));
                    }
                }
                exited = live.process.wait_exit(Duration::ZERO).ok().flatten();
            }
            for (pending, response) in answered {
                self.check_response(index, &pending, &response);
            }
            let tag = self.tag_of(index);
            for (id, pending) in overdue {
                self.violation("I5", format!("{tag} never answered #{} {:?} within {:?}", id.json(), pending.request, pending.deadline - pending.sent));
            }
            if let Some(status) = exited {
                self.violation("I8", format!("{tag} exited on its own with {status}"));
                if let Some(entry) = self.routers.get_mut(index) {
                    *entry = None;
                }
            }
        }
    }

    fn check_response(&mut self, index: usize, pending: &Pending, response: &Value) {
        self.checked += 1;
        let tag = self.tag_of(index);
        let reply = match ToolReply::from_response(response) {
            Ok(reply) => reply,
            Err(error) => return self.violation("I5", format!("{tag} {:?}: {error}", pending.request)),
        };
        if let Err(error) = reply.envelope() {
            return self.violation("I5", format!("{tag} {:?}: {error}", pending.request));
        }
        if let Some(code) = reply.code() {
            if !ErrorCode::ALL.iter().any(|known| known.as_str() == code) {
                self.violation("I5", format!("{tag} {:?}: undocumented code {code}", pending.request));
            } else if code == ErrorCode::Unexpected.as_str() {
                self.violation("I5", format!("{tag} {:?}: unexpected: {}", pending.request, reply.message().unwrap_or_default()));
            }
            return;
        }
        match &pending.request {
            Request::List => match reply.slots() {
                Ok(slots) => {
                    self.slots.clear();
                    for slot in &slots {
                        self.learn(slot);
                    }
                    self.check_rehomed(&tag, pending.sent);
                }
                Err(error) => self.violation("I5", format!("{tag} list_slots: {error}")),
            },
            Request::Spawn(_) => match reply.slot() {
                Ok(slot) => self.check_spawned(index, &slot),
                Err(error) => self.violation("I6", format!("{tag} spawn_slot: {error}")),
            },
            Request::Close(slot) => {
                if reply.payload() == Some(json!({"closed": true})) {
                    self.slots.remove(slot);
                }
            }
            Request::Call { slot: Some(slot), .. } => {
                if let (Ok(echo), Some(identity)) = (reply.echo(), self.names.get(slot).copied())
                    && (echo.pid, echo.port) != identity
                {
                    self.violation("I4", format!("{tag}: a call for slot {slot} {identity:?} reached ({}, {})", echo.pid, echo.port));
                }
            }
            Request::Call { slot: None, .. } => {}
        }
    }

    fn learn(&mut self, slot: &SlotView) {
        self.listed_pids.insert(slot.pid);
        let identity = (slot.pid, slot.port);
        if let Some(known) = self.names.get(&slot.slot_id).copied()
            && known != identity
        {
            self.violation("I4", format!("slot {} moved from {known:?} to {identity:?}", slot.slot_id));
        }
        self.names.insert(slot.slot_id.clone(), identity);
        self.slots.insert(slot.slot_id.clone(), slot.clone());
    }

    fn check_spawned(&mut self, index: usize, slot: &SlotView) {
        let tag = self.tag_of(index);
        let Some(router_pid) = self.routers.get(index).and_then(Option::as_ref).map(|live| live.process.pid()) else {
            return;
        };
        if slot.adopted {
            self.violation("I6", format!("{tag} spawn_slot returned an adopted slot {slot:?}"));
        }
        match self.launched_by(slot.pid) {
            Some(owner) if owner == tag => {}
            owner => self.violation("I6", format!("{tag} spawn_slot returned {slot:?}, a process launched by {owner:?}")),
        }
        let owned = |rows: &[Row]| {
            rows.iter().any(|row| {
                row.slot_id() == Some(slot.slot_id.as_str())
                    && row.is_ready()
                    && row.listener() == Some((slot.pid, slot.port))
                    && row.router_pid() == Some(i64::from(router_pid))
                    && !row.adopted()
            })
        };
        if !owned(&state_db::rows(self.rig.home()).unwrap_or_default()) {
            let relisted = self.routers.get_mut(index).and_then(Option::as_mut).map(|live| live.process.list_slots());
            if self.settled(slot) && !owned(&state_db::rows(self.rig.home()).unwrap_or_default()) {
                self.violation("I6", format!("{tag} spawned {slot:?} but owns no ready row for it, even after listing ({relisted:?})"));
            }
        }
        self.learn(slot);
    }

    pub fn settled(&self, slot: &SlotView) -> bool {
        process::alive(slot.pid)
            && !self.licensed.contains(&slot.pid)
            && !self.lost_listener.contains(&slot.pid)
            && !self.closing.iter().any(|(_, pid)| *pid == slot.pid)
    }

    fn check_rehomed(&mut self, tag: &str, listed_at: Instant) {
        let (due, waiting): (Vec<_>, Vec<_>) = self.killed_routers.drain(..).partition(|killed| killed.at < listed_at);
        self.killed_routers = waiting;
        if due.is_empty() {
            return;
        }
        let rows = state_db::rows(self.rig.home()).unwrap_or_default();
        for killed in due {
            let left: Vec<&Row> = rows.iter().filter(|row| row.router_pid() == Some(i64::from(killed.pid)) && row.is_ready() && !row.adopted()).collect();
            if !left.is_empty() {
                self.violation("I2", format!("after {tag} listed, router {} (killed) still owns {left:?}", killed.pid));
            }
        }
    }

    pub fn audit(&mut self) {
        for index in 0..self.routers.len() {
            let fresh = self.routers.get_mut(index).and_then(Option::as_mut).map(|live| {
                let problems = live.process.problems();
                let fresh: Vec<String> = problems.iter().skip(live.reported_problems).cloned().collect();
                live.reported_problems = problems.len();
                fresh
            });
            let tag = self.tag_of(index);
            for problem in fresh.unwrap_or_default() {
                self.violation("I7", format!("{tag}: {problem}"));
            }
        }

        let rows = state_db::rows(self.rig.home()).unwrap_or_default();
        let mut seen = BTreeSet::new();
        for listener in rows.iter().filter_map(Row::listener) {
            if !seen.insert(listener) && self.reported_duplicates.insert(listener) {
                let twins: Vec<&Row> = rows.iter().filter(|row| row.listener() == Some(listener)).collect();
                self.violation("I3", format!("listener {listener:?} has more than one row: {twins:?}"));
            }
        }
        let missing: Vec<Row> = self.planted.iter().filter(|row| !rows.contains(row)).cloned().collect();
        for row in missing {
            self.violation("I9", format!("a foreign row was removed or changed: {row:?}"));
            self.planted.retain(|planted| *planted != row);
        }

        self.check_deaths();
        let users_before = self.users.len();
        self.users.retain(|user| user.running());
        self.squatters.retain(|squatter| squatter.running());
        if self.users.len() != users_before {
            self.note("forgot user Rhinos that are gone");
        }
    }

    fn check_deaths(&mut self) {
        let Ok(fakes) = self.rig.fakes() else {
            return;
        };
        let live = self.live_tags();
        let mut alive = 0;
        for fake in fakes {
            if self.reported_dead.contains(&fake.pid) {
                continue;
            }
            if process::alive(fake.pid) {
                alive += 1;
                continue;
            }
            self.reported_dead.insert(fake.pid);
            let reason = fake.exit_reason();
            let allowed = self.licensed.contains(&fake.pid)
                || matches!(reason, Some(ExitReason::ExitEarly | ExitReason::BindFailed))
                || match fake.tag() {
                    None => false,
                    Some(owner) => {
                        !live.contains(owner)
                            || self.closing.contains(&(owner.to_owned(), fake.pid))
                            || !self.listed_pids.contains(&fake.pid)
                            || self.lost_listener.contains(&fake.pid)
                    }
                };
            if !allowed {
                let who = fake.tag().map_or_else(|| "a user Rhino".to_owned(), |owner| format!("a Rhino launched by {owner}"));
                self.violation("I1", format!("{who} (pid {}) died ({reason:?}) without permission", fake.pid));
            }
        }
        self.alive_fakes = alive;
    }

    pub fn bounds(&mut self) {
        for index in 0..self.routers.len() {
            let Some(pid) = self.routers.get(index).and_then(Option::as_ref).map(|live| live.process.pid()) else {
                continue;
            };
            if let Some(kib) = process::resident_kib(pid).filter(|kib| *kib > MAX_ROUTER_KIB) {
                let tag = self.tag_of(index);
                self.violation("I10", format!("{tag} uses {kib} KiB"));
            }
        }
        let files = files::listener_file_names(self.rig.home()).unwrap_or_default();
        if files.len() > MAX_LISTENER_FILES {
            self.violation("I10", format!("{} files under ai/listeners", files.len()));
        }
    }
}
