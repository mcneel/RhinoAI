use std::time::{Duration, Instant};

use serde_json::json;

use crate::common::net::{self, Blackhole};
use crate::common::{RigError, files, process, wait};
use crate::{EXIT_BUDGET, rig, slot_of};

#[test]
fn an_announced_listener_is_adopted_once() {
    let rig = rig("adoption").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    assert!(router.list_slots().unwrap().is_empty(), "no Rhino, no slots");

    let user = rig.user_rhino("8").unwrap();
    let slots = router.list_slots().unwrap();
    assert_eq!(slots.len(), 1, "{slots:?}");
    let slot = slot_of(&slots, user.pid()).unwrap();
    assert_eq!((slot.port, slot.version.as_str(), slot.adopted), (user.port(), "8", true));
    assert_eq!(slot.endpoint, format!("http://localhost:{}", user.port()));

    files::announce(rig.home(), user.pid(), user.port(), "8").unwrap();
    assert_eq!(router.list_slots().unwrap(), slots, "a repeated announcement adds nothing");
    let echo = router.call_tool("get_selection", json!({"slot": slot.slot_id})).unwrap().echo().unwrap();
    assert_eq!((echo.pid, echo.port), (user.pid(), user.port()));

    let dead_pid = process::dead_pids(1)[0];
    let stale = files::announce(rig.home(), dead_pid, net::closed_port().unwrap(), "9").unwrap();
    let garbage = files::garbage(rig.home(), "garbage.json", b"{").unwrap();
    wait::require("stale and broken announcements are removed", Duration::from_secs(5), || {
        let listed = router.list_slots()?;
        if listed != slots {
            return Err(RigError::new(format!("a stale or broken announcement was adopted: {listed:?}")));
        }
        Ok((!stale.exists() && !garbage.exists()).then_some(()))
    })
    .unwrap();

    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
    assert!(user.running(), "an adopted Rhino outlives the router");
}

#[test]
fn departures_prune_and_win_over_announcements() {
    let rig = rig("departures").unwrap();
    let user = rig.user_rhino("9").unwrap();
    let mut router = rig.router(&[], &[]).unwrap();
    let slot = slot_of(&router.list_slots().unwrap(), user.pid()).unwrap();

    let reply = router.call_tool("run_python", json!({"slot": slot.slot_id, "script": "gone"})).unwrap();
    assert_eq!(reply.code().as_deref(), Some("rhino_closed"), "{:?}", reply.result());
    assert!(user.running(), "closing a document leaves Rhino running");
    let _squatter = rig.foreign_listener(slot.port).unwrap();
    for _ in 0..3 {
        let listed = router.list_slots().unwrap();
        assert!(listed.iter().all(|listed| (listed.pid, listed.port) != (slot.pid, slot.port)), "a departed listener came back: {listed:?}");
    }
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}

#[test]
fn stale_announcements_do_not_delay_initialize() {
    let rig = rig("stale-announcements").unwrap();
    let blackhole = Blackhole::open().unwrap();
    for pid in process::dead_pids(100) {
        files::announce(rig.home(), pid, blackhole.port(), "9").unwrap();
    }
    let started = Instant::now();
    let mut router = rig.router(&[], &[]).unwrap();
    let initialize =
        router.send("initialize", json!({"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "e2e", "version": "1"}})).unwrap();
    let reply = router.response(initialize, Duration::from_secs(10));
    let waited = started.elapsed();
    assert!(reply.is_ok() && waited < Duration::from_secs(3), "initialize took {waited:?}: {reply:?}");

    assert!(router.list_slots().unwrap().is_empty());
    wait::require("announcements of dead processes are removed", Duration::from_secs(10), || {
        Ok(files::listener_file_names(rig.home())?.is_empty().then_some(()))
    })
    .unwrap();
    assert!(router.finish(EXIT_BUDGET).unwrap().status.success());
}
