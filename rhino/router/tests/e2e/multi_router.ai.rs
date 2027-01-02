use std::collections::BTreeSet;
use std::thread;
use std::time::{Duration, Instant};

use serde_json::json;

use crate::common::{FAKE_EARLY_MS_ENV, FAKE_MODE_ENV, SPAWN_TIMEOUT, SlotView, process, state_db, wait};
use crate::{EXIT_BUDGET, PROCESS_EXIT, rig, slot_of, spawn_gate};

#[test]
fn routers_on_one_home_never_stop_each_others_rhinos() {
    let _gate = spawn_gate();
    let rig = rig("shared-home").unwrap();
    let user = rig.user_rhino("9").unwrap();
    let mut a = rig.router(&[], &[]).unwrap();
    let mut b = rig.router(&[], &[]).unwrap();

    let a_lead = a.spawn_slot(json!("9")).unwrap().slot().unwrap();
    let a_more = a.spawn_slot(json!("9")).unwrap().slot().unwrap();
    let b_own = b.spawn_slot(json!("9")).unwrap().slot().unwrap();
    assert!(![a_lead.pid, a_more.pid, b_own.pid].contains(&user.pid()), "a router put its slot inside the user's Rhino");
    assert!(b_own.pid != a_lead.pid && b_own.pid != a_more.pid, "two routers share one Rhino process");
    if cfg!(target_os = "macos") {
        assert_eq!(a_more.pid, a_lead.pid, "a second slot of one version shares the router's own Rhino on macOS");
    }

    let adopted = slot_of(&b.list_slots().unwrap(), user.pid()).unwrap();
    assert_eq!(b.call_tool("get_selection", json!({"slot": adopted.slot_id})).unwrap().echo().unwrap().pid, user.pid());
    assert_eq!(a.close_slot(&a_more.slot_id).unwrap().payload(), Some(json!({"closed": true})));
    assert!(process::alive(a_lead.pid), "closing one slot stopped the Rhino that hosts another");

    assert!(a.finish(EXIT_BUDGET).unwrap().status.success());
    process::wait_dead(a_lead.pid, PROCESS_EXIT).unwrap();
    assert!(user.running(), "a router stopped the user's Rhino");
    assert!(process::alive(b_own.pid), "a router stopped another session's Rhino");

    let listed = b.list_slots().unwrap();
    assert!(listed.contains(&b_own), "{listed:?}");
    assert!(slot_of(&listed, user.pid()).is_some(), "an exiting router took the user's Rhino away from other sessions: {listed:?}");
    assert_eq!(b.call_tool("get_selection", json!({"slot": b_own.slot_id})).unwrap().echo().unwrap().pid, b_own.pid);
    assert_eq!(b.call_tool("get_selection", json!({"slot": adopted.slot_id})).unwrap().echo().unwrap().pid, user.pid());

    assert!(b.finish(EXIT_BUDGET).unwrap().status.success());
    process::wait_dead(b_own.pid, PROCESS_EXIT).unwrap();
    assert!(user.running(), "a router stopped the user's Rhino");
}

#[test]
fn a_dead_routers_slots_stay_reachable_as_adopted() {
    let _gate = spawn_gate();
    let rig = rig("dead-router").unwrap();
    let mut a = rig.router(&[], &[]).unwrap();
    let orphan = a.spawn_slot(json!("8")).unwrap().slot().unwrap();
    let a_pid = a.pid();
    a.kill().unwrap();

    let mut b = rig.router(&[], &[]).unwrap();
    if cfg!(target_os = "linux") {
        process::wait_dead(orphan.pid, PROCESS_EXIT).unwrap();
        assert!(b.list_slots().unwrap().is_empty());
    } else {
        let rehomed = slot_of(&b.list_slots().unwrap(), orphan.pid).unwrap();
        assert_eq!((rehomed.port, rehomed.adopted), (orphan.port, true), "{rehomed:?}");
        assert_eq!(b.call_tool("get_selection", json!({"slot": rehomed.slot_id})).unwrap().echo().unwrap().pid, orphan.pid);
        assert_eq!(b.close_slot(&rehomed.slot_id).unwrap().code().as_deref(), Some("cannot_close_adopted"));
    }
    let rows = state_db::rows(rig.home()).unwrap();
    assert!(rows.iter().all(|row| row.router_pid() != Some(i64::from(a_pid)) || row.adopted()), "a dead router still owns rows: {rows:?}");
    assert!(b.finish(EXIT_BUDGET).unwrap().status.success());
    if !cfg!(target_os = "linux") {
        assert!(process::alive(orphan.pid), "a router stopped a Rhino it did not launch");
        process::kill(orphan.pid).unwrap();
    }
}

#[test]
fn a_launch_in_flight_is_never_reaped_or_twinned() {
    let _gate = spawn_gate();
    let rig = rig("launch-in-flight").unwrap();
    let mut a = rig.router(&["--startup-timeout", "30"], &[(FAKE_MODE_ENV, "slow_start:3000"), (FAKE_EARLY_MS_ENV, "1500")]).unwrap();
    let spawn = a.send_tool("spawn_slot", json!({"version": "8"})).unwrap();
    let reserved = wait::require("the spawn reserves a port", Duration::from_secs(10), || state_db::launching_port(rig.home())).unwrap();
    assert_eq!(state_db::backdate_launching(rig.home(), Duration::from_secs(95)).unwrap(), 1);

    let mut b = rig.router(&[], &[]).unwrap();
    assert_eq!(b.spawn_slot(json!("BOGUS")).unwrap().code().as_deref(), Some("rhino_not_installed"));
    let mut seen = BTreeSet::new();
    let deadline = Instant::now() + SPAWN_TIMEOUT;
    while !a.has_response(spawn) && Instant::now() < deadline {
        seen.extend(b.list_slots().unwrap().into_iter().map(|slot: SlotView| (slot.slot_id, slot.pid, slot.port, slot.adopted)));
        thread::sleep(Duration::from_millis(20));
    }

    let own = a.tool_reply(spawn, SPAWN_TIMEOUT).unwrap().slot().unwrap();
    assert_eq!((own.port, own.adopted), (reserved, false), "{own:?}");
    let launched = rig.fakes_of(&a).unwrap().into_iter().find(|fake| fake.pid == own.pid).unwrap();
    assert!(launched.stopped_ports().iter().any(|(port, _)| *port != own.port), "the launch never listened on an early port");
    assert!(a.list_slots().unwrap().contains(&own));
    let listed = b.list_slots().unwrap();
    let twins: Vec<_> = listed.iter().filter(|slot| (slot.pid, slot.port) == (own.pid, own.port)).collect();
    assert_eq!(twins.len(), 1, "{listed:?}");
    assert!(!twins[0].adopted && twins[0].slot_id == own.slot_id, "another router saw the launch as a user Rhino: {listed:?}");
    assert!(
        seen.iter().all(|(_, pid, port, adopted)| *pid != own.pid || (*port == own.port && !adopted)),
        "another router took the launch while in flight: {seen:?}"
    );
    let rows = state_db::rows(rig.home()).unwrap();
    let listeners: Vec<_> = rows.iter().filter_map(|row| row.listener()).collect();
    assert_eq!(listeners.len(), listeners.iter().collect::<BTreeSet<_>>().len(), "one listener has two rows: {rows:?}");

    assert!(b.finish(EXIT_BUDGET).unwrap().status.success());
    assert!(process::alive(own.pid));
    assert!(a.finish(EXIT_BUDGET).unwrap().status.success());
    process::wait_dead(own.pid, PROCESS_EXIT).unwrap();
}
